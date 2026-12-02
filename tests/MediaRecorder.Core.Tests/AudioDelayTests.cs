using MediaRecorder.Core.Audio;
using MediaRecorder.Core.Video;
using Xunit;

namespace MediaRecorder.Core.Tests;

public class AudioDelayTests
{
    [Fact]
    public void Delays_interleaved_samples_across_buffers()
    {
        var d = new AudioDelayLine();
        d.Configure(delaySamples: 3, channels: 2);
        // Kanal L = 1..n, Kanal R = -1..-n
        var all = new float[20];
        for (int f = 0; f < 10; f++) { all[2 * f] = f + 1; all[2 * f + 1] = -(f + 1); }
        var a = all[..6]; var b = all[6..];
        d.Process(a); d.Process(b);
        var output = a.Concat(b).ToArray();
        for (int f = 0; f < 10; f++)
        {
            float expect = f < 3 ? 0 : f - 2;
            Assert.Equal(expect, output[2 * f]);
            Assert.Equal(-expect, output[2 * f + 1]);
        }
    }

    [Fact]
    public void Zero_delay_leaves_samples_untouched()
    {
        var d = new AudioDelayLine();
        d.Configure(0, 2);
        var x = new float[] { 0.5f, -0.5f, 0.25f, -0.25f };
        d.Process(x);
        Assert.Equal(new float[] { 0.5f, -0.5f, 0.25f, -0.25f }, x);
    }

    [Fact]
    public void Same_configuration_keeps_buffer()
    {
        var d = new AudioDelayLine();
        d.Configure(2, 1);
        var x = new float[] { 1, 2 };
        d.Process(x);
        d.Configure(2, 1);
        var y = new float[] { 3, 4 };
        d.Process(y);
        Assert.Equal(new float[] { 1, 2 }, y);
    }

    [Theory]
    [InlineData(3, 25.0, 120.0)]
    [InlineData(1, 50.0, 20.0)]
    [InlineData(0, 25.0, 0.0)]
    [InlineData(20, 25.0, 400.0)] // auf 10 Frames begrenzt
    [InlineData(3, 0.0, 0.0)]
    public void Frames_to_ms(int frames, double fps, double ms) =>
        Assert.Equal(ms, AudioDelayLine.FramesToMs(frames, fps), 6);

    [Fact]
    public void Ms_to_samples_rounds() =>
        Assert.Equal(4800, AudioDelayLine.MsToSamples(100, 48000));

    [Fact]
    public void Lut_settings_clamp_delay()
    {
        Assert.Equal(10, new LutSettings { AudioDelayFrames = 99 }.Clamped().AudioDelayFrames);
        Assert.Equal(0, new LutSettings { AudioDelayFrames = -1 }.Clamped().AudioDelayFrames);
    }
}
