using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MediaRecorder.Core.Effects;
using Windows.Foundation.Collections;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Media.Effects;
using Windows.Media.MediaProperties;

namespace MediaRecorder.Effects;

/// <summary>
/// Blenden für einen Clip der Schnitt-Timeline (MediaComposition): aus Schwarz einblenden, nach Schwarz abblenden
/// und Überblendung (der Clip wird über die Blendenlänge von durchsichtig auf deckend eingeblendet, darunter liegt
/// der vorherige Clip bzw. die Spur darunter). Arbeitet auf BGRA8 im Arbeitsspeicher, mehrkernig.
///
/// Farbe und Deckkraft werden vormultipliziert geschrieben (Farbe × Alpha): Wertet der Compositor Alpha aus,
/// entsteht eine echte Überblendung; ignoriert er Alpha, wird daraus im schlimmsten Fall eine Blende aus Schwarz.
/// Parameter: siehe <see cref="EffectKeys"/>. Ohne aktive Blende wird das Bild nur kopiert.
/// </summary>
public sealed class ClipVideoEffect : IBasicVideoEffect
{
    private static readonly TimeSpan DefaultFrame = TimeSpan.FromSeconds(1 / 30.0);

    private IPropertySet? _props;
    private ClipClock _clock = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
    private TimeSpan _fadeIn, _fadeOut, _crossfadeIn;
    private string? _reported;
    private readonly byte[] _colorTable = new byte[256];
    private readonly byte[] _alphaTable = new byte[256];

    public bool IsReadOnly => false;
    public MediaMemoryTypes SupportedMemoryTypes => MediaMemoryTypes.Cpu;
    public bool TimeIndependent => false;

    public IReadOnlyList<VideoEncodingProperties> SupportedEncodingProperties =>
        new List<VideoEncodingProperties> { new VideoEncodingProperties { Subtype = MediaEncodingSubtypes.Bgra8 } };

    public void SetEncodingProperties(VideoEncodingProperties encodingProperties, IDirect3DDevice device) { }

    public void SetProperties(IPropertySet configuration)
    {
        _props = configuration;
        _clock = ClipEffectProps.Clock(configuration);
        _fadeIn = ClipEffectProps.Time(configuration, EffectKeys.FadeIn);
        _fadeOut = ClipEffectProps.Time(configuration, EffectKeys.FadeOut);
        _crossfadeIn = ClipEffectProps.Time(configuration, EffectKeys.CrossfadeIn);
        _reported = null;
    }

    public void ProcessFrame(ProcessVideoFrameContext context)
    {
        var input = context.InputFrame.SoftwareBitmap;
        var output = context.OutputFrame.SoftwareBitmap;
        try
        {
            if (input is null || output is null) return;
            var pos = _clock.Resolve(context.InputFrame.RelativeTime, context.InputFrame.Duration ?? DefaultFrame);
            ClipEffectProps.Report(_props, _clock, ref _reported);

            double gain = FadeEnvelope.Linear(pos, _clock.Duration, _fadeIn, _fadeOut);
            double alpha = _crossfadeIn > TimeSpan.Zero ? FadeEnvelope.Linear(pos, _clock.Duration, _crossfadeIn, TimeSpan.Zero) : 1;

            if ((gain >= 1 && alpha >= 1)
                || input.BitmapPixelFormat != BitmapPixelFormat.Bgra8 || output.BitmapPixelFormat != BitmapPixelFormat.Bgra8)
            {
                input.CopyTo(output);
                return;
            }

            double color = gain * alpha;
            for (int i = 0; i < 256; i++)
            {
                _colorTable[i] = (byte)Math.Clamp((int)(i * color + 0.5), 0, 255);
                _alphaTable[i] = (byte)Math.Clamp((int)(i * alpha + 0.5), 0, 255);
            }
            Apply(input, output, _colorTable, _alphaTable);
        }
        catch
        {
            // Nie den Export abbrechen: im Zweifel Bild unverändert durchreichen.
            try { input?.CopyTo(output); } catch { }
        }
    }

    private static unsafe void Apply(SoftwareBitmap input, SoftwareBitmap output, byte[] colorTable, byte[] alphaTable)
    {
        using var inBuf = input.LockBuffer(BitmapBufferAccessMode.Read);
        using var outBuf = output.LockBuffer(BitmapBufferAccessMode.Write);
        var inPlane = inBuf.GetPlaneDescription(0);
        var outPlane = outBuf.GetPlaneDescription(0);

        using var inRef = inBuf.CreateReference();
        using var outRef = outBuf.CreateReference();
        WinRT.CastExtensions.As<IMemoryBufferByteAccess>(inRef).GetBuffer(out byte* inData, out uint inCap);
        WinRT.CastExtensions.As<IMemoryBufferByteAccess>(outRef).GetBuffer(out byte* outData, out uint outCap);

        nint inBase = (nint)inData, outBase = (nint)outData;
        long inLen = inCap, outLen = outCap;
        int width = Math.Min(inPlane.Width, outPlane.Width);
        int height = Math.Min(inPlane.Height, outPlane.Height);

        Parallel.For(0, height, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, y =>
        {
            long inRow = inPlane.StartIndex + (long)y * inPlane.Stride;
            long outRow = outPlane.StartIndex + (long)y * outPlane.Stride;
            if (inRow + width * 4L > inLen || outRow + width * 4L > outLen) return;
            byte* src = (byte*)inBase + inRow;
            byte* dst = (byte*)outBase + outRow;
            for (int x = 0; x < width; x++, src += 4, dst += 4)
            {
                dst[0] = colorTable[src[0]];
                dst[1] = colorTable[src[1]];
                dst[2] = colorTable[src[2]];
                dst[3] = alphaTable[src[3]];
            }
        });
    }

    public void Close(MediaEffectClosedReason reason) { }

    public void DiscardQueuedFrames() => _clock.OnDiscontinuity();
}
