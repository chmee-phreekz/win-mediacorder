using System;
using System.IO;
using System.Text.Json;
using MediaRecorder.Core.Sharing;

namespace MediaRecorder.App.Services.Sharing;

/// <summary>Speichert die Einstellungen der Recordings-Seite in %LOCALAPPDATA%\MediaRecorder\sharing-settings.json (atomar).</summary>
public static class SharingSettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MediaRecorder", "sharing-settings.json");

    public static SharingOptions Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var o = JsonSerializer.Deserialize<SharingOptions>(File.ReadAllText(FilePath), Json) ?? new();
                if (!SharingOptions.IsValidPort(o.Port)) o.Port = SharingOptions.DefaultPort;
                return o;
            }
        }
        catch { /* beschädigt: Standardwerte */ }
        return new SharingOptions();
    }

    public static void Save(SharingOptions options)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(options, Json));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { /* nicht kritisch */ }
    }
}
