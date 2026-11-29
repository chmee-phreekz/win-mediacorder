namespace MediaRecorder.Core.Editing;

/// <summary>
/// Die sechs Effekt-Symbole links neben der Timeline. Ein Werkzeug wird beim Ablegen auf einen Clip zu einem
/// konkreten <see cref="ClipEffectKind"/> (z. B. Schwarzblende vorne = <see cref="ClipEffectKind.FadeIn"/>).
/// </summary>
public enum EffectTool
{
    /// <summary>Video: Überblendung vom vorherigen Clip derselben Spur.</summary>
    Crossfade,
    /// <summary>Video: aus Schwarz einblenden (vorne) bzw. nach Schwarz abblenden (hinten).</summary>
    FadeBlack,
    /// <summary>Video: Farblook über eine 3D-LUT (.cube), derselbe LUT-Effekt wie auf der Aufnahmeseite.</summary>
    ColorLut,
    /// <summary>Audio: auf -3 dBFS normalisieren, Kompressor -16 dB / 3:1 / +10 dB.</summary>
    AudioOptimize,
    /// <summary>Audio: Low-Cut 100 Hz, High-Cut 8 kHz, auf -3 dBFS normalisieren.</summary>
    AudioVoice,
    /// <summary>Audio: Ton einblenden (vorne) bzw. ausblenden (hinten).</summary>
    AudioFade,
}

/// <summary>Konkreter Effekt an einem Clip. Pro Clip gibt es jede Art höchstens einmal.</summary>
public enum ClipEffectKind
{
    Crossfade,
    FadeIn,
    FadeOut,
    ColorLut,
    AudioOptimize,
    AudioVoice,
    AudioFadeIn,
    AudioFadeOut,
}

/// <summary>Ein Effekt an einem Clip. Unveränderlich wie <see cref="TimelineClip"/>.</summary>
public sealed record ClipEffect
{
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MinDuration = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan MaxDuration = TimeSpan.FromSeconds(10);

    public required ClipEffectKind Kind { get; init; }
    /// <summary>Länge der Blende (nur bei Blenden/Überblendung). Wird beim Rendern auf die halbe Cliplänge begrenzt.</summary>
    public TimeSpan Duration { get; init; } = DefaultDuration;
    /// <summary>Pfad der .cube-Datei (nur <see cref="ClipEffectKind.ColorLut"/>).</summary>
    public string? LutPath { get; init; }

    public bool IsVideo => ClipEffects.IsVideo(Kind);
    public bool HasDuration => ClipEffects.HasDuration(Kind);
}

/// <summary>Regeln und Texte zu den Effekten (ohne UI, testbar).</summary>
public static class ClipEffects
{
    public static bool IsVideo(ClipEffectKind kind) => kind is ClipEffectKind.Crossfade or ClipEffectKind.FadeIn
        or ClipEffectKind.FadeOut or ClipEffectKind.ColorLut;

    public static bool IsVideoTool(EffectTool tool) => tool is EffectTool.Crossfade or EffectTool.FadeBlack or EffectTool.ColorLut;

    public static bool HasDuration(ClipEffectKind kind) => kind is ClipEffectKind.Crossfade or ClipEffectKind.FadeIn
        or ClipEffectKind.FadeOut or ClipEffectKind.AudioFadeIn or ClipEffectKind.AudioFadeOut;

    /// <summary>Effekt wirkt am Clipanfang (bleibt beim Teilen am linken Teil).</summary>
    public static bool IsHead(ClipEffectKind kind) => kind is ClipEffectKind.Crossfade or ClipEffectKind.FadeIn or ClipEffectKind.AudioFadeIn;

    /// <summary>Effekt wirkt am Clipende (bleibt beim Teilen am rechten Teil).</summary>
    public static bool IsTail(ClipEffectKind kind) => kind is ClipEffectKind.FadeOut or ClipEffectKind.AudioFadeOut;

    /// <summary>Hängt das Ergebnis davon ab, ob vorne oder hinten im Clip abgelegt wurde?</summary>
    public static bool DependsOnSide(EffectTool tool) => tool is EffectTool.Crossfade or EffectTool.FadeBlack or EffectTool.AudioFade;

    public static string ToolName(EffectTool tool) => tool switch
    {
        EffectTool.Crossfade => "Überblendung",
        EffectTool.FadeBlack => "Schwarzblende",
        EffectTool.ColorLut => "Farblook (LUT)",
        EffectTool.AudioOptimize => "Ton optimieren",
        EffectTool.AudioVoice => "Sprache optimieren",
        EffectTool.AudioFade => "Ton ein-/ausblenden",
        _ => tool.ToString(),
    };

    public static string Name(ClipEffectKind kind) => kind switch
    {
        ClipEffectKind.Crossfade => "Überblendung",
        ClipEffectKind.FadeIn => "Aus Schwarz einblenden",
        ClipEffectKind.FadeOut => "Nach Schwarz abblenden",
        ClipEffectKind.ColorLut => "Farblook (LUT)",
        ClipEffectKind.AudioOptimize => "Ton optimieren",
        ClipEffectKind.AudioVoice => "Sprache optimieren",
        ClipEffectKind.AudioFadeIn => "Ton einblenden",
        ClipEffectKind.AudioFadeOut => "Ton ausblenden",
        _ => kind.ToString(),
    };

    /// <summary>Kurzes Kürzel für die Anzeige im Clip.</summary>
    public static string Badge(ClipEffectKind kind) => kind switch
    {
        ClipEffectKind.Crossfade => "X",
        ClipEffectKind.FadeIn => "◢",
        ClipEffectKind.FadeOut => "◣",
        ClipEffectKind.ColorLut => "LUT",
        ClipEffectKind.AudioOptimize => "OPT",
        ClipEffectKind.AudioVoice => "VOX",
        ClipEffectKind.AudioFadeIn => "♪◢",
        ClipEffectKind.AudioFadeOut => "♪◣",
        _ => "?",
    };

    /// <summary>
    /// Wirksame Länge einer Blende: höchstens die halbe Cliplänge, damit sich Ein- und Ausblendung nie überlappen.
    /// </summary>
    public static TimeSpan EffectiveDuration(ClipEffect effect, TimeSpan clipDuration)
    {
        var half = TimeSpan.FromTicks(clipDuration.Ticks / 2);
        var d = effect.Duration < TimeSpan.Zero ? TimeSpan.Zero : effect.Duration;
        return d < half ? d : half;
    }

    /// <summary>Länge einer Effektart am Clip (0, wenn nicht vorhanden), bereits begrenzt.</summary>
    public static TimeSpan DurationOf(TimelineClip clip, ClipEffectKind kind) =>
        clip.GetEffect(kind) is { } e ? EffectiveDuration(e, clip.Duration) : TimeSpan.Zero;
}
