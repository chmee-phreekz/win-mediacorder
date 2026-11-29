using MediaRecorder.Core.Audio;
using MediaRecorder.Core.Editing;

namespace MediaRecorder.Core.Effects;

/// <summary>Was der Video-Effekt eines Clips tun muss (alle Längen bereits auf die halbe Cliplänge begrenzt).</summary>
public sealed record VideoEffectPlan
{
    public TimeSpan FadeIn { get; init; }
    public TimeSpan FadeOut { get; init; }
    /// <summary>Überblendung: der Clip wird über diese Länge von transparent auf deckend eingeblendet.</summary>
    public TimeSpan CrossfadeIn { get; init; }
    public string? LutPath { get; init; }

    /// <summary>Braucht der Clip den Blenden-Effekt (ClipVideoEffect)?</summary>
    public bool NeedsFade => FadeIn > TimeSpan.Zero || FadeOut > TimeSpan.Zero || CrossfadeIn > TimeSpan.Zero;
    public bool NeedsLut => !string.IsNullOrWhiteSpace(LutPath);
}

/// <summary>Übersetzt die Effekte eines Clips in Parameter für die Media-Foundation-Effekte (ohne UI, testbar).</summary>
public static class EffectPlanner
{
    public static VideoEffectPlan Video(TimelineClip clip) => new()
    {
        FadeIn = ClipEffects.DurationOf(clip, ClipEffectKind.FadeIn),
        FadeOut = ClipEffects.DurationOf(clip, ClipEffectKind.FadeOut),
        CrossfadeIn = ClipEffects.DurationOf(clip, ClipEffectKind.Crossfade),
        LutPath = clip.GetEffect(ClipEffectKind.ColorLut)?.LutPath,
    };

    /// <summary>Braucht der Clip den Spitzenpegel seiner Quelle (für die Normalisierung)?</summary>
    public static bool NeedsPeak(TimelineClip clip) =>
        clip.HasEffect(ClipEffectKind.AudioOptimize) || clip.HasEffect(ClipEffectKind.AudioVoice);

    /// <summary>
    /// Ton-Effektkette des Clips oder null, wenn er keine Toneffekte hat. <paramref name="peak"/> = Spitzenpegel
    /// (linear 0…1) im genutzten Quellbereich; null = noch unbekannt, dann wird nicht normalisiert.
    /// </summary>
    public static AudioChainSettings? Audio(TimelineClip clip, double? peak)
    {
        bool optimize = clip.HasEffect(ClipEffectKind.AudioOptimize);
        bool voice = clip.HasEffect(ClipEffectKind.AudioVoice);
        var fadeIn = ClipEffects.DurationOf(clip, ClipEffectKind.AudioFadeIn);
        var fadeOut = ClipEffects.DurationOf(clip, ClipEffectKind.AudioFadeOut);
        if (!optimize && !voice && fadeIn <= TimeSpan.Zero && fadeOut <= TimeSpan.Zero) return null;

        return new AudioChainSettings
        {
            HighPassHz = voice ? AudioPresets.VoiceHighPassHz : 0,
            LowPassHz = voice ? AudioPresets.VoiceLowPassHz : 0,
            PreGainDb = (optimize || voice) && peak is { } p ? AudioPresets.NormalizeGainDb(p) : 0,
            Compressor = optimize ? AudioPresets.OptimizeCompressor : new CompressorSettings(),
            ClipDuration = clip.Duration,
            FadeIn = fadeIn,
            FadeOut = fadeOut,
        };
    }
}
