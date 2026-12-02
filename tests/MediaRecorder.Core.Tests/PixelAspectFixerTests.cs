using MediaRecorder.Core.Recording;

namespace MediaRecorder.Core.Tests;

/// <summary>
/// Testdateien (TestData) sind 128x72-Clips mit absichtlich falschem Pixel-Seitenverhältnis 16:9, erzeugt mit
/// ffmpeg -vf setsar=16/9 (libx264 bzw. libx265, repeat-headers=1 → SPS auch im Datenstrom).
/// </summary>
public class PixelAspectFixerTests
{
    [Theory]
    [InlineData("sar169_h264.mp4")]
    [InlineData("sar169_hevc.mp4")]
    public void Fix_SetsSquarePixels_AndIsIdempotent(string name)
    {
        var path = CopyToTemp(name);
        try
        {
            long sizeBefore = new FileInfo(path).Length;

            var first = PixelAspectFixer.Fix(path);
            Assert.True(first.Changed, first.Details);
            Assert.Contains("16:9", first.Details);
            Assert.Contains("pasp 16:9", first.Details);
            Assert.Contains("(Datenstrom) 16:9", first.Details);
            Assert.Contains("tkhd", first.Details);
            Assert.Equal(sizeBefore, new FileInfo(path).Length);

            var second = PixelAspectFixer.Fix(path);
            Assert.False(second.Changed, second.Details);
            Assert.Contains("pasp 1:1", second.Details);
            Assert.DoesNotContain("16:9", second.Details);
            Assert.DoesNotContain("tkhd", second.Details);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Fix_NonMp4_IsLeftAlone()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 });
            var r = PixelAspectFixer.Fix(path);
            Assert.False(r.Changed);
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }, File.ReadAllBytes(path));
        }
        finally { File.Delete(path); }
    }

    private static string CopyToTemp(string name)
    {
        var src = Path.Combine(AppContext.BaseDirectory, "TestData", name);
        var dst = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".mp4");
        File.Copy(src, dst);
        return dst;
    }
}
