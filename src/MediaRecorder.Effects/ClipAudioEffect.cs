using System;
using System.Collections.Generic;
using MediaRecorder.Core.Audio;
using MediaRecorder.Core.Effects;
using Windows.Foundation.Collections;
using Windows.Media;
using Windows.Media.Effects;
using Windows.Media.MediaProperties;

namespace MediaRecorder.Effects;

/// <summary>
/// Ton-Effektkette für einen Clip der Schnitt-Timeline (MediaComposition): Low-/High-Cut, Normalisieren,
/// Kompressor und Ein-/Ausblenden (siehe <see cref="AudioChain"/>). Parameter: <see cref="EffectKeys"/>.
/// </summary>
public sealed class ClipAudioEffect : IBasicAudioEffect
{
    private IPropertySet? _props;
    private AudioChainSettings _settings = new();
    private AudioChain? _chain;
    private ClipClock _clock = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
    private int _channels = 2;
    private int _sampleRate = 48000;
    private string? _reported;

    public IReadOnlyList<AudioEncodingProperties> SupportedEncodingProperties
    {
        get
        {
            var list = new List<AudioEncodingProperties>();
            foreach (uint rate in new uint[] { 48000, 44100, 96000, 32000, 22050, 16000 })
            foreach (uint ch in new uint[] { 2, 1 })
            {
                var p = AudioEncodingProperties.CreatePcm(rate, ch, 32);
                p.Subtype = MediaEncodingSubtypes.Float;
                list.Add(p);
            }
            return list;
        }
    }

    public bool UseInputFrameForOutput => true;
    public bool TimeIndependent => false;

    public void SetEncodingProperties(AudioEncodingProperties encodingProperties)
    {
        _channels = (int)Math.Max(1, encodingProperties.ChannelCount);
        _sampleRate = (int)Math.Max(8000, encodingProperties.SampleRate);
        _chain = new AudioChain(_settings, _sampleRate);
    }

    public void SetProperties(IPropertySet configuration)
    {
        _props = configuration;
        _clock = ClipEffectProps.Clock(configuration);
        _reported = null;
        _settings = new AudioChainSettings
        {
            HighPassHz = ClipEffectProps.Double(configuration, EffectKeys.HighPassHz),
            LowPassHz = ClipEffectProps.Double(configuration, EffectKeys.LowPassHz),
            PreGainDb = ClipEffectProps.Double(configuration, EffectKeys.PreGainDb),
            Compressor = new CompressorSettings
            {
                Enabled = ClipEffectProps.Bool(configuration, EffectKeys.CompressorEnabled),
                ThresholdDb = ClipEffectProps.Double(configuration, EffectKeys.CompressorThresholdDb, -18),
                Ratio = ClipEffectProps.Double(configuration, EffectKeys.CompressorRatio, 3),
                GainDb = ClipEffectProps.Double(configuration, EffectKeys.CompressorGainDb, 0),
            },
            ClipDuration = _clock.Duration,
            FadeIn = ClipEffectProps.Time(configuration, EffectKeys.AudioFadeIn),
            FadeOut = ClipEffectProps.Time(configuration, EffectKeys.AudioFadeOut),
        };
        _chain = new AudioChain(_settings, _sampleRate);
    }

    public void ProcessFrame(ProcessAudioFrameContext context)
    {
        try
        {
            var chain = _chain;
            if (chain is null || chain.Settings.IsNeutral) return;
            Process(context.InputFrame, chain);
        }
        catch
        {
            // Nie aus dem Media-Foundation-Thread werfen: lieber unbearbeiteten Ton durchlassen.
        }
    }

    private unsafe void Process(AudioFrame frame, AudioChain chain)
    {
        using var buffer = frame.LockBuffer(AudioBufferAccessMode.ReadWrite);
        using var reference = buffer.CreateReference();
        var access = WinRT.CastExtensions.As<IMemoryBufferByteAccess>(reference);
        access.GetBuffer(out byte* data, out uint capacity);
        int count = (int)(Math.Min(buffer.Length, capacity) / sizeof(float));
        var frameDuration = TimeSpan.FromSeconds(count / (double)_channels / _sampleRate);

        var pos = _clock.Resolve(frame.RelativeTime, frameDuration);
        ClipEffectProps.Report(_props, _clock, ref _reported);
        chain.Process(new Span<float>(data, count), _channels, pos);
    }

    public void Close(MediaEffectClosedReason reason) => _chain?.Reset();

    public void DiscardQueuedFrames()
    {
        _chain?.Reset();
        _clock.OnDiscontinuity();
    }
}
