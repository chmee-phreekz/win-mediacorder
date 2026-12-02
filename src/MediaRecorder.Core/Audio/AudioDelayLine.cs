namespace MediaRecorder.Core.Audio;

/// <summary>
/// Feste Tonverzögerung für verschachtelte 32-Bit-Float-Samples (Ringpuffer, bearbeitet an Ort und Stelle).
/// Am Anfang kommt so viel Stille, wie verzögert wird. Beim Bearbeiten keine Speicheranforderungen;
/// nur <see cref="Configure"/> legt den Puffer neu an.
/// </summary>
public sealed class AudioDelayLine
{
    private float[] _buffer = Array.Empty<float>();
    private int _pos;

    /// <summary>Verzögerung in Samples pro Kanal.</summary>
    public int DelaySamples { get; private set; }
    public int Channels { get; private set; } = 1;

    /// <summary>Stellt die Verzögerung ein. Gleiche Werte lassen den Puffer (und damit den Ton) unberührt.</summary>
    public void Configure(int delaySamples, int channels)
    {
        delaySamples = Math.Max(0, delaySamples);
        channels = Math.Max(1, channels);
        if (delaySamples == DelaySamples && channels == Channels) return;
        DelaySamples = delaySamples;
        Channels = channels;
        _buffer = delaySamples == 0 ? Array.Empty<float>() : new float[delaySamples * channels];
        _pos = 0;
    }

    public void Reset()
    {
        Array.Clear(_buffer);
        _pos = 0;
    }

    public void Process(Span<float> interleaved)
    {
        var buf = _buffer;
        if (buf.Length == 0) return;
        int pos = _pos;
        for (int i = 0; i < interleaved.Length; i++)
        {
            float x = interleaved[i];
            interleaved[i] = buf[pos];
            buf[pos] = x;
            if (++pos == buf.Length) pos = 0;
        }
        _pos = pos;
    }

    /// <summary>Höchste einstellbare Verzögerung in Videoframes (Aufnahmeseite, LUT-Karte).</summary>
    public const int MaxFrames = 10;

    /// <summary>Frames bei <paramref name="frameRate"/> in Millisekunden (0 bei unbekannter Bildrate).</summary>
    public static double FramesToMs(int frames, double frameRate) =>
        frames <= 0 || !(frameRate > 0) ? 0 : Math.Min(frames, MaxFrames) * 1000.0 / frameRate;

    /// <summary>Millisekunden in Samples pro Kanal, gerundet.</summary>
    public static int MsToSamples(double ms, int sampleRate) =>
        !(ms > 0) || sampleRate <= 0 ? 0 : (int)Math.Round(ms * sampleRate / 1000.0);
}
