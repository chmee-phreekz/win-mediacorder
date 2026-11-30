using System;
using System.Threading.Tasks;
using Windows.Storage;

namespace MediaRecorder.App.Services.Sharing;

/// <summary>Länge und Gesamtbitrate einer Mediendatei aus den Windows-Metadaten (Shell-Eigenschaften).</summary>
public static class RecordingInfoReader
{
    public readonly record struct Info(TimeSpan Duration, long BitrateBps);

    public static async Task<Info> ReadAsync(string path, long sizeBytes)
    {
        TimeSpan duration = TimeSpan.Zero;
        long bitrate = 0;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            var video = await file.Properties.GetVideoPropertiesAsync();
            duration = video.Duration;
            bitrate = video.Bitrate; // Summe aus Video- und Audiobitrate
            if (duration <= TimeSpan.Zero)
            {
                var music = await file.Properties.GetMusicPropertiesAsync();
                duration = music.Duration;
                bitrate = music.Bitrate;
            }
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, $"Metadaten lesen: {path}");
        }
        // Fehlt die Angabe (oder nur die Videobitrate bekannt): Durchschnitt aus Größe und Länge.
        if (duration > TimeSpan.Zero)
        {
            long average = (long)(sizeBytes * 8 / duration.TotalSeconds);
            if (bitrate <= 0 || bitrate > average * 2) bitrate = average;
        }
        return new Info(duration, bitrate);
    }
}
