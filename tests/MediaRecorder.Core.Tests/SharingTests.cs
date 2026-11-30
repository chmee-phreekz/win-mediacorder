using System.Net;
using System.Net.Http.Headers;
using MediaRecorder.Core.Sharing;

namespace MediaRecorder.Core.Tests;

public sealed class SharingTests : IAsyncLifetime
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "mr-share-" + Guid.NewGuid().ToString("N"));
    private DownloadServer _server = null!;
    private HttpClient _http = null!;
    private readonly byte[] _content = Enumerable.Range(0, 1000).Select(i => (byte)(i % 251)).ToArray();

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllBytes(Path.Combine(_folder, "Schnitt Ä 1.mp4"), _content);
        File.WriteAllBytes(Path.Combine(_folder, "Schnitt_2.exporting.mp4"), new byte[10]);
        File.WriteAllText(Path.Combine(_folder, "notiz.txt"), "geheim");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(_folder)!, "outside.mp4"), "x");
        _server = new DownloadServer(() => _folder);
        _server.Start(0);
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_server.Port}/") };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _server.DisposeAsync();
        Directory.Delete(_folder, true);
    }

    [Fact]
    public async Task Download_liefert_ganze_Datei_als_Anhang()
    {
        var url = RecordingLibrary.DownloadUrl("127.0.0.1", _server.Port, "Schnitt Ä 1.mp4");
        using var res = await _http.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("video/mp4", res.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", res.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("Schnitt Ä 1.mp4", res.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal(_content, await res.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Range_liefert_Teilstueck()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "v/" + Uri.EscapeDataString("Schnitt Ä 1.mp4"));
        req.Headers.Range = new RangeHeaderValue(100, 199);
        using var res = await _http.SendAsync(req);
        Assert.Equal(HttpStatusCode.PartialContent, res.StatusCode);
        Assert.Equal("inline", res.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal(_content[100..200], await res.Content.ReadAsByteArrayAsync());
        Assert.Equal(1000, res.Content.Headers.ContentRange?.Length);
    }

    [Fact]
    public async Task Range_ausserhalb_ergibt_416()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "f/" + Uri.EscapeDataString("Schnitt Ä 1.mp4"));
        req.Headers.Range = new RangeHeaderValue(5000, null);
        using var res = await _http.SendAsync(req);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, res.StatusCode);
    }

    [Fact]
    public async Task Head_ohne_Inhalt()
    {
        using var res = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "f/" + Uri.EscapeDataString("Schnitt Ä 1.mp4")));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(1000, res.Content.Headers.ContentLength);
    }

    [Theory]
    [InlineData("f/..%2Foutside.mp4")]
    [InlineData("f/%2E%2E%2Foutside.mp4")]
    [InlineData("f/..%5Coutside.mp4")]
    [InlineData("f/notiz.txt")]
    [InlineData("f/Schnitt_2.exporting.mp4")]
    [InlineData("f/fehlt.mp4")]
    [InlineData("f/")]
    [InlineData("irgendwas")]
    public async Task Unerlaubtes_ergibt_404(string path)
    {
        using var res = await _http.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task Post_ist_nicht_erlaubt()
    {
        using var res = await _http.PostAsync("f/x.mp4", new StringContent("x"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, res.StatusCode);
    }

    [Fact]
    public async Task Uebersicht_listet_nur_fertige_Medien()
    {
        var html = await _http.GetStringAsync("");
        Assert.Contains(WebUtility.HtmlEncode("Schnitt Ä 1.mp4"), html);
        Assert.Contains("/f/" + Uri.EscapeDataString("Schnitt Ä 1.mp4"), html);
        Assert.DoesNotContain("exporting", html);
        Assert.DoesNotContain("notiz", html);
    }

    [Fact]
    public async Task Stop_und_neu_starten()
    {
        int port = _server.Port;
        await _server.StopAsync();
        Assert.False(_server.IsRunning);
        _server.Start(port);
        Assert.True(_server.IsRunning);
        using var res = await _http.GetAsync("");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Theory]
    [InlineData("bytes=0-99", 1000, DownloadServer.RangeResult.Ok, 0, 99)]
    [InlineData("bytes=900-", 1000, DownloadServer.RangeResult.Ok, 900, 999)]
    [InlineData("bytes=-100", 1000, DownloadServer.RangeResult.Ok, 900, 999)]
    [InlineData("bytes=-5000", 1000, DownloadServer.RangeResult.Ok, 0, 999)]
    [InlineData("bytes=500-99999", 1000, DownloadServer.RangeResult.Ok, 500, 999)]
    [InlineData("bytes=1000-", 1000, DownloadServer.RangeResult.Unsatisfiable, 0, 0)]
    [InlineData("bytes=0-1,5-9", 1000, DownloadServer.RangeResult.None, 0, 999)]
    [InlineData("bytes=9-5", 1000, DownloadServer.RangeResult.None, 0, 999)]
    [InlineData("items=0-1", 1000, DownloadServer.RangeResult.None, 0, 999)]
    [InlineData(null, 1000, DownloadServer.RangeResult.None, 0, 999)]
    public void ParseRange(string? header, long length, DownloadServer.RangeResult expected, long start, long end)
    {
        var r = DownloadServer.ParseRange(header, length, out var s, out var e);
        Assert.Equal(expected, r);
        if (r != DownloadServer.RangeResult.Unsatisfiable)
        {
            Assert.Equal(start, s);
            Assert.Equal(end, e);
        }
    }

    [Theory]
    [InlineData("192.168.1.5", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("169.254.3.4", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd12::1", true)]
    [InlineData("2001:db8::1", false)]
    [InlineData("::ffff:192.168.0.2", true)]
    public void Nur_lokales_Netz(string ip, bool expected) =>
        Assert.Equal(expected, NetworkAddresses.IsLocalNetwork(IPAddress.Parse(ip)));

    [Fact]
    public void Adressen_echte_Karte_mit_Gateway_zuerst()
    {
        var ranked = NetworkAddresses.Rank(new[]
        {
            new LanAddress(IPAddress.Parse("172.20.0.1"), "vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", false, true),
            new LanAddress(IPAddress.Parse("169.254.10.1"), "Ethernet 2", "Realtek", false, false),
            new LanAddress(IPAddress.Parse("192.168.56.1"), "Ethernet 3", "VirtualBox Host-Only", false, true),
            new LanAddress(IPAddress.Parse("10.0.0.7"), "Ethernet", "Intel I219", false, false),
            new LanAddress(IPAddress.Parse("192.168.1.20"), "WLAN", "Intel Wi-Fi 6", true, false),
            new LanAddress(IPAddress.Parse("127.0.0.1"), "Loopback", "", false, false),
        });
        Assert.Equal(new[] { "192.168.1.20", "10.0.0.7", "172.20.0.1", "192.168.56.1", "169.254.10.1" },
            ranked.Select(r => r.Text).ToArray());
    }

    [Fact]
    public void Virtuelle_Adapter_erkannt()
    {
        Assert.True(NetworkAddresses.LooksVirtual("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter"));
        Assert.False(NetworkAddresses.LooksVirtual("WLAN", "Intel(R) Wi-Fi 6 AX201 160MHz"));
    }

    [Fact]
    public void Liste_ohne_Zwischendateien_neueste_zuerst()
    {
        var newer = Path.Combine(_folder, "B.wmv");
        File.WriteAllBytes(newer, new byte[1]);
        File.SetLastWriteTimeUtc(newer, DateTime.UtcNow.AddMinutes(5));
        var names = RecordingLibrary.List(_folder).Select(f => f.Name).ToArray();
        Assert.Equal(new[] { "B.wmv", "Schnitt Ä 1.mp4" }, names);
    }

    [Fact]
    public void Links()
    {
        Assert.Equal("http://192.168.1.20:8090/f/Schnitt%20%C3%84%201.mp4", RecordingLibrary.DownloadUrl("192.168.1.20", 8090, "Schnitt Ä 1.mp4"));
        Assert.Equal("http://pc/", RecordingLibrary.BaseUrl("pc", 80));
    }

    [Fact]
    public void QrCode_ist_Png()
    {
        var png = QrCodeImage.Png("http://192.168.1.20:8090/f/Schnitt.mp4");
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png[..4]);
    }

    [Fact]
    public void Dateinamen_im_Kopf_sind_ASCII()
    {
        var cd = DownloadServer.ContentDisposition("Ä \"x\".mp4", true);
        Assert.All(cd, c => Assert.True(c < 128));
        Assert.StartsWith("attachment; filename=\"_ _x_.mp4\"", cd);
    }
}
