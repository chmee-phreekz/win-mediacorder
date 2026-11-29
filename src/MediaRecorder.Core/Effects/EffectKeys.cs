namespace MediaRecorder.Core.Effects;

/// <summary>
/// Schlüssel im PropertySet der Clip-Effekte (MediaRecorder.Effects). Eine Quelle für App und Effekte.
/// Zeiten als Ticks (long), Pegel/Frequenzen als double.
/// </summary>
public static class EffectKeys
{
    // Zeitbezug des Clips (siehe ClipClock)
    public const string SourceIn = "SourceIn";
    public const string TimelineStart = "TimelineStart";
    public const string Duration = "Duration";
    /// <summary>int: -1 = automatisch erkennen, sonst (int)ClipTimeBase.</summary>
    public const string ForceTimeBase = "ForceTimeBase";
    /// <summary>Rückmeldung des Effekts: erkannte Zeitbasis als Text (für das Protokoll).</summary>
    public const string DetectedTimeBase = "DetectedTimeBase";

    // Video
    public const string FadeIn = "FadeIn";
    public const string FadeOut = "FadeOut";
    public const string CrossfadeIn = "CrossfadeIn";

    // Audio
    public const string HighPassHz = "HighPassHz";
    public const string LowPassHz = "LowPassHz";
    public const string PreGainDb = "PreGainDb";
    public const string CompressorEnabled = "CompressorEnabled";
    public const string CompressorThresholdDb = "CompressorThresholdDb";
    public const string CompressorRatio = "CompressorRatio";
    public const string CompressorGainDb = "CompressorGainDb";
    public const string AudioFadeIn = "AudioFadeIn";
    public const string AudioFadeOut = "AudioFadeOut";

    // LUT (vorhandener LutEffect)
    public const string LutEnabled = "Enabled";
    public const string LutPath = "LutPath";
    public const string LutVersion = "Version";
    /// <summary>bool: LUT sofort beim Einrichten laden (Export: kein Frame ohne Look).</summary>
    public const string LutLoadSynchronously = "LoadSynchronously";
}
