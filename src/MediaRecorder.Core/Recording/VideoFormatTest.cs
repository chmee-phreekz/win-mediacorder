using System;
using System.Collections.Generic;

namespace MediaRecorder.Core.Recording;

/// <summary>Gespeichertes Ergebnis von „Formate testen“ für ein Videogerät.</summary>
public sealed class VideoFormatTestResult
{
    public DateTime TestedAt { get; set; }
    /// <summary>Formatschlüssel (<see cref="VideoFormatKey"/>), die funktioniert haben.</summary>
    public List<string> Working { get; set; } = new();
    /// <summary>Formatschlüssel, die nicht funktioniert haben (Absturz, keine Bilder, Testaufnahme gescheitert).</summary>
    public List<string> Failed { get; set; } = new();
    /// <summary>Eine Zeile pro Format für die Anzeige und das Protokoll.</summary>
    public List<string> Details { get; set; } = new();

    public bool IsUsable => Working.Count > 0;
}

/// <summary>
/// Bericht des Testprozesses für genau ein Format. Der Test läuft in einem eigenen Prozess, damit ein Absturz
/// von Treiber oder Media Foundation nie die App selbst beendet. Der Prozess schreibt diesen Bericht nach jedem
/// Schritt neu; stürzt er ab, zeigt <see cref="Step"/>, wo.
/// </summary>
public sealed class FormatProbeReport
{
    public string Step { get; set; } = "";
    public bool Finished { get; set; }
    public int Frames { get; set; }
    public double MeasuredFps { get; set; }
    public long RecordedBytes { get; set; }
    public string? Error { get; set; }
    /// <summary>Nur beim Auflisten: alle Formate, die das Gerät meldet.</summary>
    public List<Devices.VideoCaptureFormat>? Formats { get; set; }
}

public static class FormatProbeRules
{
    /// <summary>Mindestens so viele Bilder müssen im Messfenster ankommen.</summary>
    public const int MinFrames = 5;
    /// <summary>Gemessene Bildrate muss mindestens diesen Anteil der angegebenen erreichen.</summary>
    public const double MinFpsRatio = 0.5;

    /// <summary>
    /// Bewertet einen Testbericht. <paramref name="report"/> null = Prozess hat nichts geschrieben;
    /// <paramref name="exitCode"/> null = nach Zeitüberschreitung abgebrochen.
    /// </summary>
    public static (bool Ok, string Reason) Judge(FormatProbeReport? report, int? exitCode, double expectedFps)
    {
        if (report is null)
            return (false, exitCode is null ? "keine Antwort (Zeitüberschreitung)" : $"Testprozess sofort beendet (Code {exitCode})");
        if (!report.Finished)
        {
            string where = string.IsNullOrEmpty(report.Step) ? "" : $" bei „{report.Step}“";
            string what = exitCode is null ? "hängt" : "abgestürzt";
            return (false, $"{what}{where}{(report.Error is null ? "" : ": " + report.Error)}");
        }
        if (report.Error is not null) return (false, report.Error);
        if (report.Frames < MinFrames) return (false, $"keine Bilder ({report.Frames})");
        if (expectedFps > 0 && report.MeasuredFps < expectedFps * MinFpsRatio)
            return (false, $"nur {report.MeasuredFps:0.#} von {expectedFps:0.##} fps");
        if (report.RecordedBytes <= 0) return (false, "Testaufnahme leer");
        return (true, $"ok, {report.MeasuredFps:0.#} fps gemessen");
    }
}
