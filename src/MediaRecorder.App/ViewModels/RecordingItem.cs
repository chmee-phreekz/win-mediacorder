using System;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaRecorder.Core.Sharing;

namespace MediaRecorder.App.ViewModels;

/// <summary>Eine Zeile der Recordings-Liste.</summary>
public sealed partial class RecordingItem : ObservableObject
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    public RecordingItem(FileInfo file)
    {
        FullPath = file.FullName;
        Name = file.Name;
        SizeBytes = file.Length;
        Modified = file.LastWriteTime;
    }

    public string FullPath { get; }
    public string Name { get; }
    public long SizeBytes { get; }
    public DateTime Modified { get; }

    public string DateText => Modified.ToString("dd.MM.yyyy", De);
    public string TimeText => Modified.ToString("HH:mm", De);
    public string SizeText => DownloadServer.FormatSize(SizeBytes);

    [ObservableProperty] public partial TimeSpan? Duration { get; set; }
    [ObservableProperty] public partial long? BitrateBps { get; set; }

    /// <summary>Download-Link, null solange der Server aus ist.</summary>
    [ObservableProperty] public partial string? DownloadUrl { get; set; }

    public string DurationText => Duration is { } d && d > TimeSpan.Zero ? DownloadServer.FormatDuration(d) : "–";

    public string BitrateText => BitrateBps switch
    {
        null or <= 0 => "–",
        >= 1_000_000 => (BitrateBps.Value / 1_000_000.0).ToString("0.0", De) + " Mbit/s",
        _ => (BitrateBps.Value / 1000.0).ToString("0", De) + " kbit/s",
    };

    public bool HasLink => DownloadUrl is not null;

    /// <summary>Gleiche Datei mit unverändertem Inhalt? Dann bleiben die gelesenen Metadaten gültig.</summary>
    public bool Matches(FileInfo file) =>
        string.Equals(file.FullName, FullPath, StringComparison.OrdinalIgnoreCase)
        && file.Length == SizeBytes && file.LastWriteTime == Modified;

    partial void OnDurationChanged(TimeSpan? value) => OnPropertyChanged(nameof(DurationText));
    partial void OnBitrateBpsChanged(long? value) => OnPropertyChanged(nameof(BitrateText));
    partial void OnDownloadUrlChanged(string? value) => OnPropertyChanged(nameof(HasLink));
}
