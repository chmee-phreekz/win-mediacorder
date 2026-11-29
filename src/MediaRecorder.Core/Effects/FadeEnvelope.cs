namespace MediaRecorder.Core.Effects;

/// <summary>Blendenkurven (ohne UI, testbar). Positionen relativ zum Clipanfang.</summary>
public static class FadeEnvelope
{
    /// <summary>
    /// Linearer Verlauf 0…1 für Ein-/Ausblendung: vorne über <paramref name="fadeIn"/> von 0 auf 1,
    /// hinten über <paramref name="fadeOut"/> von 1 auf 0. Ohne Blende 1.
    /// </summary>
    public static double Linear(TimeSpan position, TimeSpan duration, TimeSpan fadeIn, TimeSpan fadeOut)
    {
        double g = 1;
        if (fadeIn > TimeSpan.Zero && position < fadeIn)
            g = Math.Min(g, Math.Max(0, position.TotalSeconds / fadeIn.TotalSeconds));
        var remaining = duration - position;
        if (fadeOut > TimeSpan.Zero && remaining < fadeOut)
            g = Math.Min(g, Math.Max(0, remaining.TotalSeconds / fadeOut.TotalSeconds));
        return Math.Clamp(g, 0, 1);
    }

    /// <summary>
    /// Für Ton: weicher Verlauf (Sinus-Viertel). Klingt natürlicher als linear, weil das Ohr logarithmisch hört.
    /// </summary>
    public static double Smooth(TimeSpan position, TimeSpan duration, TimeSpan fadeIn, TimeSpan fadeOut)
    {
        double x = Linear(position, duration, fadeIn, fadeOut);
        return Math.Sin(x * Math.PI / 2);
    }
}
