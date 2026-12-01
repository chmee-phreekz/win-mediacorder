using System;
using System.IO;
using System.Text.Json;

namespace MediaRecorder.App.Services.Editing;

/// <summary>Einstellungen der Schnittseite.</summary>
public sealed class EditSettings
{
    /// <summary>Ordner für den Bild-Schnellzugriff über dem Medienpool. null = keiner gewählt (Bereich ausgeblendet).</summary>
    public string? QuickImagesFolder { get; set; }
}

/// <summary>Speichert die Einstellungen der Schnittseite in %LOCALAPPDATA%\MediaRecorder\edit-settings.json (atomar).</summary>
public static class EditSettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MediaRecorder", "edit-settings.json");

    public static EditSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<EditSettings>(File.ReadAllText(FilePath), Json) ?? new();
        }
        catch { /* beschädigt: Standardwerte */ }
        return new EditSettings();
    }

    public static void Save(EditSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Json));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { /* nicht kritisch */ }
    }
}
