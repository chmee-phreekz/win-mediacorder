using System;
using System.IO;
using MediaRecorder.App.Services.Recording;
using MediaRecorder.Core.Sharing;

namespace MediaRecorder.App.Services.Sharing;

/// <summary>
/// Wo die fertigen Schnitte liegen: ein eigener Ordner (Einstellungen) oder, wenn keiner gewählt ist,
/// der Unterordner „Recordings“ im Aufnahmeordner. Das Aufnahme-ViewModel meldet hier jede Änderung;
/// Schnitt-Export und Recordings-Seite lesen den Ordner.
/// Alle Zugriffe geschehen auf dem UI-Thread.
/// </summary>
public static class RecordingsLocation
{
    private static string _outputFolder;
    private static string? _customFolder;

    static RecordingsLocation()
    {
        var options = RecordingSettingsStore.Load();
        _outputFolder = options.OutputFolder;
        _customFolder = Normalize(options.RecordingsFolder);
    }

    private static string? Normalize(string? path) => string.IsNullOrWhiteSpace(path) ? null : path;

    /// <summary>Der Recordings-Ordner hat sich geändert (anderer Aufnahmeordner gewählt).</summary>
    public static event EventHandler? Changed;

    /// <summary>Ein Export in den Recordings-Ordner ist fertig (Pfad der neuen Datei).</summary>
    public static event EventHandler<string>? FileAdded;

    public static string OutputFolder
    {
        get => _outputFolder;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || string.Equals(value, _outputFolder, StringComparison.OrdinalIgnoreCase)) return;
            _outputFolder = value;
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    /// <summary>Eigener Ordner für die fertigen Schnitte, null = „Recordings“ im Aufnahmeordner.</summary>
    public static string? CustomFolder
    {
        get => _customFolder;
        set
        {
            value = Normalize(value);
            if (string.Equals(value, _customFolder, StringComparison.OrdinalIgnoreCase)) return;
            _customFolder = value;
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    public static string Folder => _customFolder ?? RecordingLibrary.FolderFor(_outputFolder);

    /// <summary>Legt den Ordner bei Bedarf an und gibt ihn zurück.</summary>
    public static string EnsureFolder()
    {
        Directory.CreateDirectory(Folder);
        return Folder;
    }

    public static bool Contains(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            return string.Equals(dir, Path.GetFullPath(Folder).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static void NotifyFileAdded(string path) => FileAdded?.Invoke(null, path);
}
