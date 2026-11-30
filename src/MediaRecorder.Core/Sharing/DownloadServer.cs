using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Text = System.Text;

namespace MediaRecorder.Core.Sharing;

/// <summary>
/// Kleiner HTTP-Server, der die Dateien des Recordings-Ordners im lokalen Netz zum Download anbietet.
///
/// Bewusst auf <see cref="TcpListener"/> gebaut statt HttpListener: HttpListener braucht für Adressen außer
/// localhost eine URL-Reservierung mit Adminrechten (netsh http add urlacl), ASP.NET Core eine weitere Laufzeit.
///
/// Robustheit und Sicherheit:
/// - nur GET und HEAD, nur Dateien direkt im Ordner mit Medien-Endung (kein Pfad, kein „..“),
/// - nur Absender aus privaten Netzen (<see cref="NetworkAddresses.IsLocalNetwork"/>),
/// - Range-Anfragen (Fortsetzen, Vorspulen im Handy-Player), begrenzte Zahl gleichzeitiger Verbindungen, Zeitlimits,
/// - Dateien werden geteilt geöffnet: Löschen oder Umbenennen im Explorer bleibt während eines Downloads möglich.
/// </summary>
public sealed class DownloadServer : IAsyncDisposable
{
    public const int MaxConnections = 32;
    private const int MaxHeaderBytes = 16 * 1024;
    private const int BufferSize = 256 * 1024;

    private readonly Func<string> _folder;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _slots = new(MaxConnections, MaxConnections);
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    /// <param name="folder">Liefert den aktuellen Recordings-Ordner (kann sich zur Laufzeit ändern).</param>
    public DownloadServer(Func<string> folder) => _folder = folder;

    /// <summary>Zeit für das Lesen der Anfrage-Kopfzeilen.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>So lange darf ein Handy beim Download stocken, bevor die Verbindung getrennt wird.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Überschrift der Übersichtsseite.</summary>
    public string Title { get; set; } = "Media Recorder";

    /// <summary>Optional: Länge einer Datei für die Übersichtsseite (die App kennt sie aus den Windows-Metadaten).</summary>
    public Func<string, TimeSpan?>? DurationLookup { get; set; }

    /// <summary>Kurze Meldungen fürs Protokoll (Downloads, Fehler). Kommt aus Hintergrund-Threads.</summary>
    public event EventHandler<string>? Message;

    public bool IsRunning { get { lock (_gate) return _listener is not null; } }

    /// <summary>Tatsächlicher Port (bei Start mit 0 der vom System gewählte).</summary>
    public int Port { get; private set; }

    /// <summary>Startet den Server auf allen IPv4-Adressen. Wirft <see cref="SocketException"/>, wenn der Port belegt ist.</summary>
    public void Start(int port)
    {
        lock (_gate)
        {
            if (_listener is not null) throw new InvalidOperationException("Der Server läuft bereits.");
            var listener = new TcpListener(IPAddress.Any, port);
            // Kein SO_REUSEADDR: ein zweiter Prozess auf demselben Port soll auffallen, nicht still Anfragen abfangen.
            if (OperatingSystem.IsWindows()) listener.Server.ExclusiveAddressUse = true;
            listener.Start(backlog: 64);
            _listener = listener;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _cts = new CancellationTokenSource();
            _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
        }
    }

    public async Task StopAsync()
    {
        Task? loop;
        lock (_gate)
        {
            if (_listener is null) return;
            _cts!.Cancel();
            _listener.Stop();
            _listener = null;
            loop = _acceptLoop;
            _acceptLoop = null;
        }
        if (loop is not null)
        {
            try { await loop.ConfigureAwait(false); }
            catch { /* Abbruch beim Beenden */ }
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                if (ct.IsCancellationRequested) break;
                Report($"Verbindung angenommen mit Fehler: {ex.SocketErrorCode}");
                continue;
            }
            _ = Task.Run(() => HandleClientAsync(client, ct));
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverToken)
    {
        using (client)
        {
            // Zu viele Verbindungen: sofort schließen statt den Rechner zu überlasten.
            if (!_slots.Wait(0)) return;
            try
            {
                client.NoDelay = true;
                var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                var stream = client.GetStream();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                cts.CancelAfter(RequestTimeout);

                var request = await ReadRequestAsync(stream, cts.Token).ConfigureAwait(false);
                if (request is null)
                {
                    await SendTextAsync(stream, 400, "Bad Request", "Ungültige Anfrage.", false, cts.Token).ConfigureAwait(false);
                    return;
                }

                cts.CancelAfter(IdleTimeout);
                if (remote is null || !NetworkAddresses.IsLocalNetwork(remote))
                {
                    Report($"Anfrage von {remote} abgewiesen (nicht im lokalen Netz).");
                    await SendTextAsync(stream, 403, "Forbidden", "Nur im lokalen Netz verfügbar.", request.IsHead, cts.Token).ConfigureAwait(false);
                    return;
                }
                await RouteAsync(stream, request, remote, cts).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { /* Zeitlimit oder Server gestoppt */ }
            catch (IOException) { /* Gegenstelle hat getrennt (Download abgebrochen) */ }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                Report($"Fehler bei einer Anfrage: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _slots.Release();
            }
        }
    }

    private async Task RouteAsync(NetworkStream stream, HttpRequest request, IPAddress remote, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        if (request.Method is not ("GET" or "HEAD"))
        {
            await SendTextAsync(stream, 405, "Method Not Allowed", "Nur GET und HEAD.", false, ct, "Allow: GET, HEAD\r\n").ConfigureAwait(false);
            return;
        }

        var path = request.Path;
        if (path is "/" or "/index.html")
        {
            var html = BuildIndexPage();
            await SendBytesAsync(stream, 200, "OK", "text/html; charset=utf-8", Text.Encoding.UTF8.GetBytes(html), request.IsHead, ct).ConfigureAwait(false);
            return;
        }

        bool download = path.StartsWith("/f/", StringComparison.Ordinal);
        bool inline = path.StartsWith("/v/", StringComparison.Ordinal);
        if (download || inline)
        {
            string name;
            try { name = Uri.UnescapeDataString(path[3..]); }
            catch (UriFormatException) { name = ""; }
            var full = RecordingLibrary.Resolve(_folder(), name);
            if (full is null)
            {
                await SendTextAsync(stream, 404, "Not Found", "Datei nicht gefunden.", request.IsHead, ct).ConfigureAwait(false);
                return;
            }
            await SendFileAsync(stream, request, full, download, remote, cts).ConfigureAwait(false);
            return;
        }

        await SendTextAsync(stream, 404, "Not Found", "Nicht gefunden.", request.IsHead, ct).ConfigureAwait(false);
    }

    private async Task SendFileAsync(NetworkStream stream, HttpRequest request, string fullPath, bool attachment,
        IPAddress remote, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        FileStream file;
        try
        {
            file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1, useAsync: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await SendTextAsync(stream, 404, "Not Found", "Datei ist gerade nicht lesbar.", request.IsHead, ct).ConfigureAwait(false);
            return;
        }

        await using (file.ConfigureAwait(false))
        {
            long length = file.Length;
            var name = Path.GetFileName(fullPath);
            var range = ParseRange(request.Header("Range"), length, out long start, out long end);
            if (range == RangeResult.Unsatisfiable)
            {
                await SendHeadAsync(stream, 416, "Range Not Satisfiable",
                    $"Content-Range: bytes */{length}\r\nContent-Length: 0\r\n", ct).ConfigureAwait(false);
                return;
            }
            if (range == RangeResult.None) { start = 0; end = length - 1; }
            long count = Math.Max(0, end - start + 1);

            var headers = new StringBuilder()
                .Append("Content-Type: ").Append(RecordingLibrary.MediaTypeOf(name) ?? "application/octet-stream").Append("\r\n")
                .Append("Content-Length: ").Append(count.ToString(CultureInfo.InvariantCulture)).Append("\r\n")
                .Append("Accept-Ranges: bytes\r\n")
                .Append("Last-Modified: ").Append(File.GetLastWriteTimeUtc(fullPath).ToString("R", CultureInfo.InvariantCulture)).Append("\r\n")
                .Append("Content-Disposition: ").Append(ContentDisposition(name, attachment)).Append("\r\n");
            if (range == RangeResult.Ok)
                headers.Append(CultureInfo.InvariantCulture, $"Content-Range: bytes {start}-{end}/{length}\r\n");

            bool partial = range == RangeResult.Ok;
            await SendHeadAsync(stream, partial ? 206 : 200, partial ? "Partial Content" : "OK", headers.ToString(), ct).ConfigureAwait(false);
            if (request.IsHead || count == 0) return;

            if (start == 0 && attachment) Report($"Download „{name}“ an {remote}");
            file.Seek(start, SeekOrigin.Begin);
            var buffer = new byte[(int)Math.Min(BufferSize, count)];
            long left = count;
            while (left > 0)
            {
                int read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct).ConfigureAwait(false);
                if (read <= 0) break; // Datei wurde währenddessen gekürzt: Verbindung endet, Client merkt die Lücke.
                // Zeitlimit gilt pro Paket: ein langsames WLAN ist erlaubt, ein hängender Client nicht.
                cts.CancelAfter(IdleTimeout);
                await stream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                left -= read;
            }
        }
    }

    // ---------------------------------------------------------------- Übersichtsseite

    private string BuildIndexPage()
    {
        var folder = _folder();
        var files = RecordingLibrary.List(folder);
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"de\"><head><meta charset=\"utf-8\">")
          .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
          .Append("<title>").Append(WebUtility.HtmlEncode(Title)).Append(" · Recordings</title><style>")
          .Append(":root{color-scheme:dark}body{margin:0;font-family:'Segoe UI',system-ui,sans-serif;background:#1c1c1c;color:#f3f3f3}")
          .Append("header{padding:20px 16px 8px}h1{font-size:22px;margin:0}p.sub{margin:4px 0 0;color:#a0a0a0;font-size:14px}")
          .Append("ul{list-style:none;margin:0;padding:8px 16px 24px}li{background:#2b2b2b;border-radius:8px;padding:12px 14px;margin:8px 0}")
          .Append(".n{font-weight:600;word-break:break-all}.m{color:#a0a0a0;font-size:13px;margin:4px 0 10px}")
          .Append("a.b{display:inline-block;padding:8px 14px;border-radius:6px;text-decoration:none;margin-right:8px;font-size:14px}")
          .Append("a.p{background:#4cc2ff;color:#000}a.s{background:#3a3a3a;color:#f3f3f3}.e{color:#a0a0a0;padding:0 16px}")
          .Append("</style></head><body><header><h1>").Append(WebUtility.HtmlEncode(Title)).Append("</h1>")
          .Append("<p class=\"sub\">Fertige Schnitte zum Herunterladen</p></header>");

        if (files.Count == 0)
        {
            sb.Append("<p class=\"e\">Noch keine Dateien vorhanden.</p>");
        }
        else
        {
            sb.Append("<ul>");
            foreach (var f in files)
            {
                var url = Uri.EscapeDataString(f.Name);
                var meta = new List<string> { f.LastWriteTime.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture) };
                if (DurationLookup?.Invoke(f.FullName) is TimeSpan d && d > TimeSpan.Zero) meta.Add(FormatDuration(d));
                meta.Add(FormatSize(f.Length));
                sb.Append("<li><div class=\"n\">").Append(WebUtility.HtmlEncode(f.Name)).Append("</div>")
                  .Append("<div class=\"m\">").Append(WebUtility.HtmlEncode(string.Join(" · ", meta))).Append("</div>")
                  .Append("<a class=\"b p\" href=\"/f/").Append(url).Append("\">Herunterladen</a>")
                  .Append("<a class=\"b s\" href=\"/v/").Append(url).Append("\">Abspielen</a></li>");
            }
            sb.Append("</ul>");
        }
        sb.Append("</body></html>");
        return sb.ToString();
    }

    public static string FormatDuration(TimeSpan d) =>
        d.TotalHours >= 1 ? d.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : d.ToString(@"m\:ss", CultureInfo.InvariantCulture);

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.00", CultureInfo.GetCultureInfo("de-DE")) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.0", CultureInfo.GetCultureInfo("de-DE")) + " MB",
        >= 1L << 10 => (bytes / (double)(1L << 10)).ToString("0", CultureInfo.GetCultureInfo("de-DE")) + " KB",
        _ => bytes.ToString(CultureInfo.InvariantCulture) + " B",
    };

    // ---------------------------------------------------------------- HTTP-Grundlagen

    public enum RangeResult { None, Ok, Unsatisfiable }

    /// <summary>
    /// Wertet einen „Range: bytes=…“-Kopf aus (eine Spanne; mehrere Spannen werden ignoriert und die ganze Datei geschickt).
    /// </summary>
    public static RangeResult ParseRange(string? header, long length, out long start, out long end)
    {
        start = 0;
        end = length - 1;
        if (string.IsNullOrWhiteSpace(header)) return RangeResult.None;
        header = header.Trim();
        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return RangeResult.None;
        var spec = header[6..].Trim();
        if (spec.Contains(',')) return RangeResult.None;
        int dash = spec.IndexOf('-');
        if (dash < 0) return RangeResult.None;
        var first = spec[..dash].Trim();
        var last = spec[(dash + 1)..].Trim();

        if (first.Length == 0)
        {
            // „bytes=-500“: die letzten 500 Bytes.
            if (!long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out long suffix)) return RangeResult.None;
            if (suffix == 0 || length == 0) return RangeResult.Unsatisfiable;
            start = Math.Max(0, length - suffix);
            end = length - 1;
            return RangeResult.Ok;
        }

        if (!long.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out start)) return RangeResult.None;
        if (last.Length == 0)
        {
            end = length - 1;
        }
        else
        {
            if (!long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out end)) return RangeResult.None;
            if (end < start) { start = 0; end = length - 1; return RangeResult.None; }
            end = Math.Min(end, length - 1);
        }
        if (start >= length) return RangeResult.Unsatisfiable;
        return RangeResult.Ok;
    }

    /// <summary>Content-Disposition mit ASCII-Ersatznamen und dem echten Namen nach RFC 5987 (Umlaute, Leerzeichen).</summary>
    public static string ContentDisposition(string fileName, bool attachment)
    {
        var ascii = new StringBuilder(fileName.Length);
        foreach (var c in fileName)
            ascii.Append(c is >= ' ' and <= '~' and not '"' and not '\\' and not ';' ? c : '_');
        return $"{(attachment ? "attachment" : "inline")}; filename=\"{ascii}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
    }

    private sealed record HttpRequest(string Method, string Path, Dictionary<string, string> Headers)
    {
        public bool IsHead => Method == "HEAD";
        public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
    }

    private static async Task<HttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxHeaderBytes];
        int filled = 0;
        int headerEnd = -1;
        while (headerEnd < 0)
        {
            if (filled == buffer.Length) return null; // Kopf zu groß
            int read = await stream.ReadAsync(buffer.AsMemory(filled), ct).ConfigureAwait(false);
            if (read == 0) return null;
            int searchFrom = Math.Max(0, filled - 3);
            filled += read;
            headerEnd = buffer.AsSpan(searchFrom, filled - searchFrom).IndexOf("\r\n\r\n"u8);
            if (headerEnd >= 0) headerEnd += searchFrom;
        }

        var text = Text.Encoding.Latin1.GetString(buffer, 0, headerEnd);
        var lines = text.Split("\r\n");
        var parts = lines[0].Split(' ');
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) return null;

        var target = parts[1];
        // Absolute Form (Proxy-Stil) auf den Pfad reduzieren.
        if (Uri.TryCreate(target, UriKind.Absolute, out var abs) && abs.Scheme is "http" or "https") target = abs.AbsolutePath;
        if (!target.StartsWith('/')) return null;
        int q = target.IndexOfAny(new[] { '?', '#' });
        if (q >= 0) target = target[..q];

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }
        return new HttpRequest(parts[0].ToUpperInvariant(), target, headers);
    }

    private static Task SendHeadAsync(NetworkStream stream, int status, string reason, string headers, CancellationToken ct)
    {
        var head = $"HTTP/1.1 {status} {reason}\r\n{headers}Cache-Control: no-cache\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n";
        return stream.WriteAsync(Text.Encoding.ASCII.GetBytes(head), ct).AsTask();
    }

    private static async Task SendBytesAsync(NetworkStream stream, int status, string reason, string contentType, byte[] body,
        bool headOnly, CancellationToken ct, string extraHeaders = "")
    {
        await SendHeadAsync(stream, status, reason,
            $"Content-Type: {contentType}\r\nContent-Length: {body.Length}\r\n{extraHeaders}", ct).ConfigureAwait(false);
        if (!headOnly) await stream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private static Task SendTextAsync(NetworkStream stream, int status, string reason, string text, bool headOnly,
        CancellationToken ct, string extraHeaders = "") =>
        SendBytesAsync(stream, status, reason, "text/plain; charset=utf-8", Text.Encoding.UTF8.GetBytes(text), headOnly, ct, extraHeaders);

    private void Report(string message)
    {
        try { Message?.Invoke(this, message); }
        catch { /* Protokoll darf den Server nicht stören */ }
    }
}
