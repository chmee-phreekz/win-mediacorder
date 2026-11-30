namespace MediaRecorder.Core.Sharing;

/// <summary>
/// Der Ordner „Recordings“ im Aufnahmeordner: hier landen die fertigen Schnitte. Die Seite „Recordings“ listet ihn auf,
/// der Download-Server stellt genau diese Dateien im lokalen Netz bereit.
/// </summary>
public static class RecordingLibrary
{
    public const string FolderName = "Recordings";

    private static readonly Dictionary<string, string> MediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp4"] = "video/mp4",
        [".m4v"] = "video/mp4",
        [".mov"] = "video/quicktime",
        [".wmv"] = "video/x-ms-wmv",
        [".mp3"] = "audio/mpeg",
        [".m4a"] = "audio/mp4",
        [".wav"] = "audio/wav",
    };

    public static string FolderFor(string outputFolder) => Path.Combine(outputFolder, FolderName);

    /// <summary>MIME-Typ für den Download, null = keine Mediendatei, wird weder gelistet noch ausgeliefert.</summary>
    public static string? MediaTypeOf(string fileName) =>
        MediaTypes.TryGetValue(Path.GetExtension(fileName), out var type) ? type : null;

    /// <summary>
    /// Fertige Mediendatei? Halbe Exporte (*.exporting.mp4, siehe ExportService) und versteckte Dateien zählen nicht.
    /// </summary>
    public static bool IsMediaFile(string fileName)
    {
        var name = Path.GetFileName(fileName);
        if (string.IsNullOrEmpty(name) || name.StartsWith('.')) return false;
        if (name.Contains(".exporting.", StringComparison.OrdinalIgnoreCase)) return false;
        return MediaTypeOf(name) is not null;
    }

    /// <summary>Alle fertigen Mediendateien im Ordner, neueste zuerst. Fehlt der Ordner, ist die Liste leer.</summary>
    public static IReadOnlyList<FileInfo> List(string folder)
    {
        try
        {
            var dir = new DirectoryInfo(folder);
            if (!dir.Exists) return Array.Empty<FileInfo>();
            return dir.EnumerateFiles()
                .Where(f => IsMediaFile(f.Name) && (f.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Array.Empty<FileInfo>();
        }
    }

    /// <summary>
    /// Sucht eine Datei des Ordners über ihren reinen Dateinamen (aus einer URL). Alles, was aus dem Ordner
    /// herausführen könnte (Pfadtrenner, „..“, Laufwerksangaben), wird abgelehnt.
    /// </summary>
    public static string? Resolve(string folder, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 255) return null;
        if (fileName.IndexOfAny(new[] { '/', '\\', ':', '\0' }) >= 0 || fileName.Contains("..")) return null;
        if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        if (!IsMediaFile(fileName)) return null;

        try
        {
            var root = Path.GetFullPath(folder);
            var full = Path.GetFullPath(Path.Combine(root, fileName));
            if (!string.Equals(Path.GetDirectoryName(full), root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
                return null;
            var info = new FileInfo(full);
            if (!info.Exists || (info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) return null;
            return full;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Download-Link einer Datei, so wie ihn der <see cref="DownloadServer"/> versteht.</summary>
    public static string DownloadUrl(string host, int port, string fileName) => $"{BaseUrl(host, port)}f/{Uri.EscapeDataString(fileName)}";

    /// <summary>Übersichtsseite des Servers mit allen Dateien.</summary>
    public static string BaseUrl(string host, int port) => port == 80 ? $"http://{host}/" : $"http://{host}:{port}/";
}
