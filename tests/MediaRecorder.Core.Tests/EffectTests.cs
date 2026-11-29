using MediaRecorder.Core.Audio;
using MediaRecorder.Core.Editing;
using MediaRecorder.Core.Effects;

namespace MediaRecorder.Core.Tests;

public class EffectTests
{
    private static TimeSpan S(double s) => TimeSpan.FromSeconds(s);

    private static (Timeline tl, MediaAsset video, MediaAsset silent, MediaAsset audio) Setup()
    {
        var tl = new Timeline();
        var video = new MediaAsset { Path = @"C:\a.mp4", Kind = MediaKind.Video, Duration = S(10), Width = 1920, Height = 1080, HasAudio = true };
        var silent = new MediaAsset { Path = @"C:\b.mp4", Kind = MediaKind.Video, Duration = S(6), Width = 1920, Height = 1080 };
        var audio = new MediaAsset { Path = @"C:\c.mp3", Kind = MediaKind.Audio, Duration = S(20), HasAudio = true };
        tl.RegisterAsset(video);
        tl.RegisterAsset(silent);
        tl.RegisterAsset(audio);
        return (tl, video, silent, audio);
    }

    // ---------- Ablegen / Auflösen ----------

    [Fact]
    public void FadeBlack_HeadAndTail_ResolveToFadeInAndOut()
    {
        var (tl, v, _, _) = Setup();
        var c = tl.AddClip(v.Id, 0);
        Assert.Equal((c.Id, ClipEffectKind.FadeIn), tl.ResolveTool(c.Id, EffectTool.FadeBlack, atHead: true));
        Assert.Equal((c.Id, ClipEffectKind.FadeOut), tl.ResolveTool(c.Id, EffectTool.FadeBlack, atHead: false));
    }

    [Fact]
    public void Crossfade_OnTail_TargetsNextAdjacentClip()
    {
        var (tl, v, s, _) = Setup();
        var a = tl.AddClip(v.Id, 0);
        var b = tl.AddClip(s.Id, 0);
        Assert.Equal((b.Id, ClipEffectKind.Crossfade), tl.ResolveTool(a.Id, EffectTool.Crossfade, atHead: false));
        Assert.Equal(a, tl.PreviousAdjacent(tl.Find(b.Id)!));
    }

    [Fact]
    public void Crossfade_OnTailWithoutFollowingClip_Throws()
    {
        var (tl, v, _, _) = Setup();
        var a = tl.AddClip(v.Id, 0);
        Assert.Throws<InvalidOperationException>(() => tl.ResolveTool(a.Id, EffectTool.Crossfade, atHead: false));
    }

    [Fact]
    public void VideoEffectOnAudioClip_AndAudioEffectOnSilentClip_AreRejected()
    {
        var (tl, _, s, au) = Setup();
        var music = tl.AddClip(au.Id, Timeline.AudioTrack);
        var mute = tl.AddClip(s.Id, 0);
        Assert.Throws<InvalidOperationException>(() => tl.ResolveTool(music.Id, EffectTool.FadeBlack, true));
        Assert.Throws<InvalidOperationException>(() => tl.ResolveTool(mute.Id, EffectTool.AudioOptimize, true));
        Assert.Throws<InvalidOperationException>(() => tl.SetEffect(mute.Id, new ClipEffect { Kind = ClipEffectKind.AudioVoice }));
    }

    [Fact]
    public void SetEffect_ReplacesSameKind_AndIsUndoable()
    {
        var (tl, v, _, _) = Setup();
        var c = tl.AddClip(v.Id, 0);
        tl.SetEffect(c.Id, new ClipEffect { Kind = ClipEffectKind.FadeIn });
        tl.SetEffect(c.Id, new ClipEffect { Kind = ClipEffectKind.FadeIn, Duration = S(2) });
        var now = tl.Find(c.Id)!;
        Assert.Single(now.Effects);
        Assert.Equal(S(2), now.GetEffect(ClipEffectKind.FadeIn)!.Duration);

        tl.Undo();
        Assert.Equal(ClipEffect.DefaultDuration, tl.Find(c.Id)!.GetEffect(ClipEffectKind.FadeIn)!.Duration);
        tl.Undo();
        Assert.Empty(tl.Find(c.Id)!.Effects);
    }

    [Fact]
    public void SetEffect_ClampsDuration_AndLutNeedsPath()
    {
        var (tl, v, _, _) = Setup();
        var c = tl.AddClip(v.Id, 0);
        tl.SetEffect(c.Id, new ClipEffect { Kind = ClipEffectKind.FadeOut, Duration = S(60) });
        Assert.Equal(ClipEffect.MaxDuration, tl.Find(c.Id)!.GetEffect(ClipEffectKind.FadeOut)!.Duration);
        Assert.Throws<InvalidOperationException>(() => tl.SetEffect(c.Id, new ClipEffect { Kind = ClipEffectKind.ColorLut }));
    }

    [Fact]
    public void Split_KeepsFadeInLeft_FadeOutRight_StaticEffectsOnBoth()
    {
        var (tl, v, _, _) = Setup();
        var c = tl.AddClip(v.Id, 0);
        tl.SetEffect(c.Id, new ClipEffect { Kind = ClipEffectKind.FadeIn });
        tl.SetEffect(c.Id, new ClipEffect { Kind = ClipEffectKind.FadeOut });
        tl.SetEffect(c.Id, new ClipEffect { Kind = ClipEffectKind.AudioOptimize });

        var right = tl.Split(S(5), c.Id).Single();
        var l = tl.Find(c.Id)!;
        var r = tl.Find(right)!;
        Assert.True(l.HasEffect(ClipEffectKind.FadeIn));
        Assert.False(l.HasEffect(ClipEffectKind.FadeOut));
        Assert.False(r.HasEffect(ClipEffectKind.FadeIn));
        Assert.True(r.HasEffect(ClipEffectKind.FadeOut));
        Assert.True(l.HasEffect(ClipEffectKind.AudioOptimize) && r.HasEffect(ClipEffectKind.AudioOptimize));
    }

    [Fact]
    public void CutRange_DropsFadesAtRemovedEdges()
    {
        var (tl, v, _, _) = Setup();
        var c = tl.AddClip(v.Id, 0);
        tl.SetEffect(c.Id, new ClipEffect { Kind = ClipEffectKind.FadeIn });
        tl.SetEffect(c.Id, new ClipEffect { Kind = ClipEffectKind.FadeOut });
        tl.CutRange(S(0), S(2)); // Anfang weg
        var rest = tl.GetClips(0).Single();
        Assert.False(rest.HasEffect(ClipEffectKind.FadeIn));
        Assert.True(rest.HasEffect(ClipEffectKind.FadeOut));
    }

    [Fact]
    public void RemoveAndClearEffects()
    {
        var (tl, v, _, _) = Setup();
        var c = tl.AddClip(v.Id, 0);
        tl.SetEffect(c.Id, new ClipEffect { Kind = ClipEffectKind.FadeIn });
        tl.SetEffect(c.Id, new ClipEffect { Kind = ClipEffectKind.AudioFadeOut });
        Assert.True(tl.RemoveEffect(c.Id, ClipEffectKind.FadeIn));
        Assert.False(tl.RemoveEffect(c.Id, ClipEffectKind.FadeIn));
        Assert.True(tl.ClearEffects(c.Id));
        Assert.Empty(tl.Find(c.Id)!.Effects);
    }

    // ---------- Planung ----------

    [Fact]
    public void Planner_LimitsFadesToHalfClip()
    {
        var (tl, _, s, _) = Setup();
        var c = tl.AddClip(s.Id, 0); // 6 s
        tl.SetEffect(c.Id, new ClipEffect { Kind = ClipEffectKind.FadeIn, Duration = S(5) });
        var plan = EffectPlanner.Video(tl.Find(c.Id)!);
        Assert.Equal(S(3), plan.FadeIn);
        Assert.True(plan.NeedsFade);
        Assert.False(plan.NeedsLut);
    }

    [Fact]
    public void Planner_Audio_OptimizeAndVoice()
    {
        var (tl, v, _, _) = Setup();
        var c = tl.AddClip(v.Id, 0);
        Assert.Null(EffectPlanner.Audio(c, 0.5));

        c = tl.SetEffect(c.Id, new ClipEffect { Kind = ClipEffectKind.AudioOptimize });
        var opt = EffectPlanner.Audio(c, 0.5)!;
        Assert.Equal(-3 - 20 * Math.Log10(0.5), opt.PreGainDb, 3);
        Assert.Equal(-16, opt.Compressor.ThresholdDb);
        Assert.Equal(3, opt.Compressor.Ratio);
        Assert.Equal(10, opt.Compressor.GainDb);
        Assert.Equal(0, opt.HighPassHz);

        c = tl.SetEffect(c.Id, new ClipEffect { Kind = ClipEffectKind.AudioVoice });
        c = tl.RemoveEffect(c.Id, ClipEffectKind.AudioOptimize) ? tl.Find(c.Id)! : c;
        var voice = EffectPlanner.Audio(c, null)!;
        Assert.Equal(100, voice.HighPassHz);
        Assert.Equal(8000, voice.LowPassHz);
        Assert.Equal(0, voice.PreGainDb); // Pegel noch unbekannt
        Assert.False(voice.Compressor.Enabled);
    }

    [Theory]
    [InlineData(1.0, -3)]
    [InlineData(0.1, 17)]
    [InlineData(0.0, 0)]
    [InlineData(1e-6, 0)]
    public void NormalizeGain(double peak, double expected) =>
        Assert.Equal(expected, AudioPresets.NormalizeGainDb(peak), 2);

    // ---------- Kurven ----------

    [Fact]
    public void FadeEnvelope_Linear()
    {
        Assert.Equal(0, FadeEnvelope.Linear(S(0), S(10), S(2), S(2)));
        Assert.Equal(0.5, FadeEnvelope.Linear(S(1), S(10), S(2), S(2)), 6);
        Assert.Equal(1, FadeEnvelope.Linear(S(5), S(10), S(2), S(2)));
        Assert.Equal(0.25, FadeEnvelope.Linear(S(9.5), S(10), S(2), S(2)), 6);
        Assert.Equal(1, FadeEnvelope.Linear(S(0), S(10), TimeSpan.Zero, TimeSpan.Zero));
    }

    // ---------- Uhr ----------

    [Fact]
    public void ClipClock_DetectsSourceTimeOnFirstFrame()
    {
        var clock = new ClipClock(sourceIn: S(4), timelineStart: S(20), duration: S(3));
        Assert.Equal(TimeSpan.Zero, clock.Resolve(S(4), S(0.04)));
        Assert.Equal(ClipTimeBase.Source, clock.Detected);
        Assert.Equal(S(1), clock.Resolve(S(5), S(0.04)));
    }

    [Fact]
    public void ClipClock_DetectsClipTimeOnFirstFrame()
    {
        var clock = new ClipClock(S(4), S(20), S(3));
        Assert.Equal(TimeSpan.Zero, clock.Resolve(S(0), S(0.04)));
        Assert.Equal(ClipTimeBase.Clip, clock.Detected);
        Assert.Equal(S(2), clock.Resolve(S(2), S(0.04)));
    }

    [Fact]
    public void ClipClock_DetectsCompositionTime_MidClipWhenUnambiguous()
    {
        var clock = new ClipClock(S(4), S(20), S(3));
        clock.OnDiscontinuity();
        Assert.Equal(S(1.5), clock.Resolve(S(21.5), S(0.04)));
        Assert.Equal(ClipTimeBase.Composition, clock.Detected);
    }

    [Fact]
    public void ClipClock_UnknownTime_CountsFrames()
    {
        var clock = new ClipClock(S(0), S(0), S(3));
        Assert.Equal(TimeSpan.Zero, clock.Resolve(null, S(0.5)));
        Assert.Equal(S(0.5), clock.Resolve(null, S(0.5)));
        Assert.Equal(S(1), clock.Resolve(null, S(0.5)));
    }

    [Fact]
    public void ClipClock_Forced()
    {
        var clock = new ClipClock(S(4), S(20), S(3), ClipTimeBase.Composition);
        Assert.Equal(S(1), clock.Resolve(S(21), S(0.04)));
    }

    // ---------- Ton ----------

    [Fact]
    public void Biquad_VoiceFilters_AttenuateOutsideBand()
    {
        var hp = Biquad.HighPass(100, 48000);
        var lp = Biquad.LowPass(8000, 48000);
        Assert.Equal(1 / Math.Sqrt(2), hp.MagnitudeAt(100, 48000), 2);   // -3 dB an der Grenze
        Assert.True(hp.MagnitudeAt(25, 48000) < 0.07);                   // 2 Oktaven darunter ≈ -24 dB
        Assert.Equal(1, hp.MagnitudeAt(1000, 48000), 2);
        Assert.Equal(1 / Math.Sqrt(2), lp.MagnitudeAt(8000, 48000), 2);
        Assert.Equal(1, lp.MagnitudeAt(1000, 48000), 2);
        Assert.True(lp.MagnitudeAt(20000, 48000) < 0.1);
    }

    [Fact]
    public void AudioChain_NormalizesAndFades()
    {
        const int rate = 48000;
        var settings = new AudioChainSettings { PreGainDb = AudioPresets.NormalizeGainDb(0.25), ClipDuration = S(1), FadeIn = S(0.5) };
        var chain = new AudioChain(settings, rate);
        var buf = new float[rate * 2];
        for (int i = 0; i < rate; i++) buf[2 * i] = buf[2 * i + 1] = 0.25f * (i % 2 == 0 ? 1 : -1);
        chain.Process(buf, 2, TimeSpan.Zero);

        Assert.Equal(0f, buf[0], 3);                                   // Blende beginnt bei 0
        float target = (float)Math.Pow(10, -3 / 20.0);
        Assert.Equal(target, Math.Abs(buf[2 * (rate - 1)]), 2);        // nach der Blende: -3 dBFS (Limiter greift kaum)
        Assert.All(buf, v => Assert.InRange(v, -1f, 1f));
    }

    [Fact]
    public void AudioChain_OptimizeNeverClips()
    {
        var settings = new AudioChainSettings { PreGainDb = AudioPresets.NormalizeGainDb(0.9), Compressor = AudioPresets.OptimizeCompressor, ClipDuration = S(1) };
        var chain = new AudioChain(settings, 48000);
        var buf = new float[48000];
        for (int i = 0; i < buf.Length; i++) buf[i] = (float)(0.9 * Math.Sin(i * 0.05));
        chain.Process(buf, 1, TimeSpan.Zero);
        Assert.All(buf, v => Assert.InRange(v, -1f, 1f));
    }
}
