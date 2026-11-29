namespace MediaRecorder.Core.Audio;

/// <summary>
/// Biquad-Filter 2. Ordnung (Butterworth, 12 dB/Oktave) nach dem RBJ-Audio-EQ-Cookbook, mehrkanalig für
/// verschachtelte 32-Bit-Float-Samples. Echtzeitfähig: keine Speicheranforderungen in <see cref="Process"/>.
/// </summary>
public sealed class Biquad
{
    public const int MaxChannels = 8;
    private const double ButterworthQ = 0.7071067811865476;

    private double _b0, _b1, _b2, _a1, _a2;
    private readonly double[] _x1 = new double[MaxChannels], _x2 = new double[MaxChannels];
    private readonly double[] _y1 = new double[MaxChannels], _y2 = new double[MaxChannels];

    private Biquad() { }

    public static Biquad HighPass(double cutoffHz, int sampleRate) => new Biquad().Design(cutoffHz, sampleRate, highPass: true);
    public static Biquad LowPass(double cutoffHz, int sampleRate) => new Biquad().Design(cutoffHz, sampleRate, highPass: false);

    private Biquad Design(double cutoffHz, int sampleRate, bool highPass)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        // Grenzfrequenz sicher unter Nyquist halten (z. B. 8 kHz-Tiefpass bei 16 kHz Abtastrate).
        double f = Math.Clamp(cutoffHz, 10, sampleRate * 0.45);
        double w0 = 2 * Math.PI * f / sampleRate;
        double cos = Math.Cos(w0), alpha = Math.Sin(w0) / (2 * ButterworthQ);
        double a0 = 1 + alpha;
        if (highPass)
        {
            _b0 = (1 + cos) / 2 / a0;
            _b1 = -(1 + cos) / a0;
            _b2 = (1 + cos) / 2 / a0;
        }
        else
        {
            _b0 = (1 - cos) / 2 / a0;
            _b1 = (1 - cos) / a0;
            _b2 = (1 - cos) / 2 / a0;
        }
        _a1 = -2 * cos / a0;
        _a2 = (1 - alpha) / a0;
        return this;
    }

    public void Reset()
    {
        Array.Clear(_x1); Array.Clear(_x2); Array.Clear(_y1); Array.Clear(_y2);
    }

    /// <summary>Filtert verschachtelte Samples (L R L R …) an Ort und Stelle. Kanäle über <see cref="MaxChannels"/> bleiben unverändert.</summary>
    public void Process(Span<float> interleaved, int channels)
    {
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        int ch = Math.Min(channels, MaxChannels);
        for (int i = 0; i + channels <= interleaved.Length; i += channels)
        {
            for (int c = 0; c < ch; c++)
            {
                double x = interleaved[i + c];
                double y = _b0 * x + _b1 * _x1[c] + _b2 * _x2[c] - _a1 * _y1[c] - _a2 * _y2[c];
                _x2[c] = _x1[c]; _x1[c] = x;
                _y2[c] = _y1[c]; _y1[c] = y;
                interleaved[i + c] = (float)y;
            }
        }
    }

    /// <summary>Betragsfrequenzgang bei <paramref name="hz"/> (für Tests).</summary>
    public double MagnitudeAt(double hz, int sampleRate)
    {
        double w = 2 * Math.PI * hz / sampleRate;
        var z1 = System.Numerics.Complex.FromPolarCoordinates(1, -w);
        var z2 = z1 * z1;
        var num = _b0 + _b1 * z1 + _b2 * z2;
        var den = 1 + _a1 * z1 + _a2 * z2;
        return (num / den).Magnitude;
    }
}
