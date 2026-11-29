using System;
using MediaRecorder.Core.Effects;
using Windows.Foundation.Collections;

namespace MediaRecorder.Effects;

/// <summary>Liest die Parameter der Clip-Effekte aus dem PropertySet (Schlüssel: <see cref="EffectKeys"/>).</summary>
internal static class ClipEffectProps
{
    public static TimeSpan Time(IPropertySet p, string key) =>
        p.TryGetValue(key, out var v) ? v switch
        {
            long l => TimeSpan.FromTicks(l),
            int i => TimeSpan.FromTicks(i),
            TimeSpan t => t,
            double d => TimeSpan.FromSeconds(d),
            _ => TimeSpan.Zero,
        } : TimeSpan.Zero;

    public static double Double(IPropertySet p, string key, double fallback = 0) =>
        p.TryGetValue(key, out var v) ? v switch { double d => d, float f => f, int i => i, long l => l, _ => fallback } : fallback;

    public static bool Bool(IPropertySet p, string key) => p.TryGetValue(key, out var v) && v is bool b && b;

    public static ClipClock Clock(IPropertySet p)
    {
        int forced = p.TryGetValue(EffectKeys.ForceTimeBase, out var f) && f is int i ? i : -1;
        return new ClipClock(Time(p, EffectKeys.SourceIn), Time(p, EffectKeys.TimelineStart), Time(p, EffectKeys.Duration),
            forced is >= 0 and <= 2 ? (ClipTimeBase)forced : null);
    }

    /// <summary>Meldet die erkannte Zeitbasis einmalig zurück (nur zur Diagnose im Protokoll).</summary>
    public static void Report(IPropertySet? p, ClipClock clock, ref string? reported)
    {
        var text = (clock.Forced ?? clock.Detected)?.ToString();
        if (text is null || text == reported || p is null) return;
        reported = text;
        try { p[EffectKeys.DetectedTimeBase] = text; } catch { }
    }
}
