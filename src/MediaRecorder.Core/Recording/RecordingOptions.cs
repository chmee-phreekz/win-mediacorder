using System;
using System.IO;
using MediaRecorder.Core.Audio;
using MediaRecorder.Core.Encoding;
using MediaRecorder.Core.Video;

namespace MediaRecorder.Core.Recording;

public enum RecordingState
{
    Idle,
    Initializing,
    Previewing,
    Recording,
    Paused,
    Stopping,
    Faulted
}

/// <summary>Alles, was für eine Aufnahme gewählt wurde. Wird als JSON gespeichert und beim Start wiederhergestellt.</summary>
public sealed class RecordingOptions
{
    public string? VideoDeviceId { get; set; }
    public string? AudioDeviceId { get; set; }

    /// <summary>Null = Gerät wählt selbst (meist höchste Auflösung).</summary>
    public string? VideoFormatKey { get; set; }

    /// <summary>
    /// Formate, die den Treiber oder den Windows-Kameradienst abstürzen ließen, als "Geräte-ID|Format".
    /// Werden nie mehr automatisch gewählt, auch nach einem Neustart nicht.
    /// </summary>
    public System.Collections.Generic.List<string> BadVideoFormats { get; set; } = new();

    /// <summary>
    /// Ergebnis von „Formate testen“ (Einstellungen) pro Geräte-ID. Ist ein Gerät getestet, bietet die App nur noch
    /// die Formate an, die im Test Bilder geliefert und eine Testaufnahme geschafft haben.
    /// </summary>
    public System.Collections.Generic.Dictionary<string, VideoFormatTestResult> TestedVideoFormats { get; set; } = new();

    /// <summary>Gerät schlicht öffnen wie die Windows-Kamera-App: Standardformat, keine Effekte, keine Pegelanzeige.</summary>
    public bool CameraCompatibilityMode { get; set; }

    /// <summary>
    /// App-Version, in der der Kompatibilitätsmodus nach einem Absturz automatisch eingeschaltet wurde.
    /// Null = von Hand geschaltet. Nach einem Update schaltet die App ihn einmal selbst wieder aus.
    /// </summary>
    public string? CameraCompatibilityAutoVersion { get; set; }

    public EncodingSettings Encoding { get; set; } = new();

    /// <summary>Kompressor für den Audioeingang (wirkt auf Aufnahme und VU-Meter).</summary>
    public CompressorSettings Compressor { get; set; } = new();

    /// <summary>LUT für das Videosignal (wirkt auf Aufnahme und Vorschau).</summary>
    public LutSettings Lut { get; set; } = new();

    public string OutputFolder { get; set; } =
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);

    /// <summary>
    /// Ordner für die fertigen Schnitte (Recordings-Seite, Download-Server, Export-Vorschlag).
    /// Null oder leer = Unterordner „Recordings“ im Aufnahmeordner.
    /// </summary>
    public string? RecordingsFolder { get; set; }

    /// <summary>Platzhalter: {date} {time} {device} {project}.</summary>
    public string FileNamePattern { get; set; } = "Aufnahme_{date}_{time}";

    /// <summary>
    /// Projektname von der Aufnahmeseite. Ist er gesetzt, heißt die Datei „Projektname_Datum_Uhrzeit“
    /// (oder wie im Muster, wenn es {project} enthält). Leer = nur das Muster.
    /// </summary>
    public string? ProjectName { get; set; }

    /// <summary>Unter diesem freien Speicher (MB) wird die Aufnahme sauber beendet, bevor die Datei beschädigt wird.</summary>
    public long MinimumFreeSpaceMb { get; set; } = 1024;

    /// <summary>Muster, das tatsächlich gilt: mit Projektname ohne {project} im Muster „{project}_{date}_{time}“.</summary>
    public string EffectivePattern()
    {
        var pattern = string.IsNullOrWhiteSpace(FileNamePattern) ? "Aufnahme_{date}_{time}" : FileNamePattern;
        var project = FileNameRules.SanitizeProjectName(ProjectName);
        if (project.Length > 0 && !pattern.Contains("{project}", StringComparison.OrdinalIgnoreCase))
            return "{project}_{date}_{time}";
        return pattern;
    }

    /// <summary>Dateiname ohne Ordner und ohne Endung, bereits für Windows bereinigt.</summary>
    public string BuildFileName(string? deviceName = null, DateTime? now = null)
    {
        var t = now ?? DateTime.Now;
        var project = FileNameRules.SanitizeProjectName(ProjectName);
        var pattern = EffectivePattern();
        bool emptyProjectSlot = project.Length == 0 && pattern.Contains("{project}", StringComparison.OrdinalIgnoreCase);
        var name = pattern
            .Replace("{date}", t.ToString("yyyy-MM-dd"))
            .Replace("{time}", t.ToString("HH-mm-ss"))
            .Replace("{device}", deviceName ?? "Gerät")
            .Replace("{project}", emptyProjectSlot ? "\u0001" : project, StringComparison.OrdinalIgnoreCase);

        if (emptyProjectSlot)
        {
            // Leerer Projektname im Muster: den Platzhalter samt angrenzendem Trenner entfernen,
            // damit kein „_2026-12-01“ oder „Aufnahme__…“ entsteht.
            name = name.Replace("_\u0001", "").Replace("\u0001_", "").Replace("-\u0001", "").Replace("\u0001-", "")
                       .Replace(" \u0001", "").Replace("\u0001 ", "").Replace("\u0001", "");
        }

        name = FileNameRules.Sanitize(name);
        return name.Length > 0 ? name : "Aufnahme_" + t.ToString("yyyy-MM-dd_HH-mm-ss");
    }

    /// <summary>Kürzel für fertig geschnittene Versionen: „Projektname_rdy_Datum_Uhrzeit“.</summary>
    public const string ReadyTag = "rdy";

    /// <summary>
    /// Vorschlag für den Export-Dateinamen (ohne Ordner und Endung). Mit Projektname „Projektname_rdy_Datum_Uhrzeit“,
    /// ohne Projektname wie bisher „Schnitt_Datum_Uhrzeit“.
    /// </summary>
    public string BuildExportFileName(DateTime? now = null)
    {
        var t = now ?? DateTime.Now;
        var stamp = t.ToString("yyyy-MM-dd_HH-mm-ss");
        var project = FileNameRules.SanitizeProjectName(ProjectName);
        return project.Length > 0 ? $"{project}_{ReadyTag}_{stamp}" : $"Schnitt_{stamp}";
    }

    /// <summary>Freier Pfad im Ordner: hängt _2, _3 … an, wenn es die Datei schon gibt.</summary>
    public static string UniquePath(string folder, string name, string extension)
    {
        var ext = extension.StartsWith('.') ? extension : "." + extension;
        var path = Path.Combine(folder, name + ext);
        for (int i = 2; File.Exists(path); i++)
            path = Path.Combine(folder, $"{name}_{i}{ext}");
        return path;
    }

    public string BuildFilePath(string extension, string? deviceName = null, DateTime? now = null)
    {
        var name = BuildFileName(deviceName, now);

        var ext = extension.StartsWith('.') ? extension : "." + extension;
        var path = Path.Combine(OutputFolder, name + ext);

        // Nie eine bestehende Datei überschreiben.
        for (int i = 2; File.Exists(path); i++)
            path = Path.Combine(OutputFolder, $"{name}_{i}{ext}");

        return path;
    }
}

public static class VideoFormatKey
{
    public static string For(Devices.VideoCaptureFormat f) =>
        $"{f.Width}x{f.Height}@{f.FrameRate:0.###}/{f.Subtype}";
}
