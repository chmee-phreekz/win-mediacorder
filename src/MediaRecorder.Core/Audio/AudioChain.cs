namespace MediaRecorder.Core.Audio;

/// <summary>
/// Einstellungen der Ton-Effektkette eines Clips. Reihenfolge der Bearbeitung:
/// Low-Cut → High-Cut → Normalisieren (fester Pegel) → Kompressor → Limiter (-0,5 dBFS, nur wenn angehoben wird) → Blende → Schutzbegrenzung auf ±1,0.
/// </summary>
public sealed record AudioChainSettings
{
    /// <summary>Hochpass (Low-Cut) in Hz, 0 = aus.</summary>
    public double HighPassHz { get; init; }
    /// <summary>Tiefpass (High-Cut) in Hz, 0 = aus.</summary>
    public double LowPassHz { get; init; }
    /// <summary>Feste Verstärkung in dB, z. B. aus der Normalisierung.</summary>
    public double PreGainDb { get; init; }
    public CompressorSettings Compressor { get; init; } = new();
    public TimeSpan ClipDuration { get; init; }
    public TimeSpan FadeIn { get; init; }
    public TimeSpan FadeOut { get; init; }

    public bool IsNeutral => HighPassHz <= 0 && LowPassHz <= 0 && Math.Abs(PreGainDb) < 0.01 && !Compressor.Enabled
                             && FadeIn <= TimeSpan.Zero && FadeOut <= TimeSpan.Zero;
}

/// <summary>Vorgaben der Ton-Effekte (Sebastians Werte).</summary>
public static class AudioPresets
{
    /// <summary>Zielspitzenpegel der Normalisierung.</summary>
    public const double NormalizeTargetDb = -3;
    /// <summary>Mehr wird nie aufgeholt (sonst würde Rauschen in Stille extrem laut).</summary>
    public const double MaxNormalizeGainDb = 30;

    /// <summary>„Ton optimieren“: Kompressor -16 dB Schwelle, 3:1, +10 dB.</summary>
    public static CompressorSettings OptimizeCompressor { get; } = new() { Enabled = true, ThresholdDb = -16, Ratio = 3, GainDb = 10 };

    /// <summary>„Sprache optimieren“: Low-Cut 100 Hz, High-Cut 8 kHz.</summary>
    public const double VoiceHighPassHz = 100;
    public const double VoiceLowPassHz = 8000;

    /// <summary>
    /// Verstärkung in dB, die den Spitzenpegel <paramref name="peak"/> (linear, 0…1) auf <paramref name="targetDb"/> bringt.
    /// Bei Stille (oder unbekanntem Pegel) 0.
    /// </summary>
    public static double NormalizeGainDb(double peak, double targetDb = NormalizeTargetDb)
    {
        if (!(peak > 1e-4)) return 0; // auch NaN
        double peakDb = 20 * Math.Log10(Math.Min(peak, 1.0));
        return Math.Clamp(targetDb - peakDb, -60, MaxNormalizeGainDb);
    }
}

/// <summary>
/// Ton-Effektkette eines Clips für 32-Bit-Float-Samples. Echtzeitfähig, keine Speicheranforderungen beim Bearbeiten.
/// </summary>
public sealed class AudioChain
{
    private readonly AudioChainSettings _settings;
    private readonly Biquad? _highPass, _lowPass;
    private readonly Compressor _compressor;
    /// <summary>Schutz nach dem Anheben: der Pegel aus der Wellenform (8 kHz, Mono) kann echte Spitzen unterschätzen.</summary>
    private readonly Compressor? _limiter;
    public static CompressorSettings LimiterSettings { get; } = new() { Enabled = true, ThresholdDb = -0.5, Ratio = 20, GainDb = 0 };
    private readonly float _preGain;
    private readonly int _sampleRate;

    public AudioChain(AudioChainSettings settings, int sampleRate)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        _settings = settings;
        _sampleRate = sampleRate;
        if (settings.HighPassHz > 0) _highPass = Biquad.HighPass(settings.HighPassHz, sampleRate);
        if (settings.LowPassHz > 0) _lowPass = Biquad.LowPass(settings.LowPassHz, sampleRate);
        _compressor = new Compressor(sampleRate) { Settings = settings.Compressor };
        _preGain = (float)Math.Pow(10, settings.PreGainDb / 20);
        if (settings.PreGainDb > 0 || settings.Compressor.Enabled)
            _limiter = new Compressor(sampleRate) { Settings = LimiterSettings };
    }

    public AudioChainSettings Settings => _settings;
    public int SampleRate => _sampleRate;

    public void Reset()
    {
        _highPass?.Reset();
        _lowPass?.Reset();
        _compressor.Reset();
        _limiter?.Reset();
    }

    /// <summary>
    /// Bearbeitet verschachtelte Samples an Ort und Stelle. <paramref name="position"/> = Clipposition des ersten Samples
    /// (für die Blenden).
    /// </summary>
    public void Process(Span<float> interleaved, int channels, TimeSpan position)
    {
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        var s = _settings;
        _highPass?.Process(interleaved, channels);
        _lowPass?.Process(interleaved, channels);

        if (_preGain != 1f)
            for (int i = 0; i < interleaved.Length; i++) interleaved[i] *= _preGain;

        _compressor.Process(interleaved, channels);
        _limiter?.Process(interleaved, channels);

        bool fades = s.FadeIn > TimeSpan.Zero || s.FadeOut > TimeSpan.Zero;
        double t0 = position.TotalSeconds, dt = 1.0 / _sampleRate;
        for (int i = 0, frame = 0; i + channels <= interleaved.Length; i += channels, frame++)
        {
            float g = 1f;
            if (fades)
                g = (float)Effects.FadeEnvelope.Smooth(TimeSpan.FromSeconds(t0 + frame * dt), s.ClipDuration, s.FadeIn, s.FadeOut);
            for (int c = 0; c < channels; c++)
                interleaved[i + c] = Math.Clamp(interleaved[i + c] * g, -1f, 1f);
        }
    }
}
