using MediaRecorder.Core.Recording;

namespace MediaRecorder.Core.Tests;

public class FormatProbeRulesTests
{
    private static FormatProbeReport Done(int frames = 90, double fps = 29.9, long bytes = 100_000) =>
        new() { Step = "fertig", Finished = true, Frames = frames, MeasuredFps = fps, RecordedBytes = bytes };

    [Fact]
    public void GoodReport_IsOk() => Assert.True(FormatProbeRules.Judge(Done(), 0, 30).Ok);

    [Fact]
    public void Crash_NamesStep()
    {
        var (ok, reason) = FormatProbeRules.Judge(new FormatProbeReport { Step = "Bilder empfangen" }, -1073741819, 30);
        Assert.False(ok);
        Assert.Contains("abgestürzt", reason);
        Assert.Contains("Bilder empfangen", reason);
    }

    [Fact]
    public void Timeout_WithoutReport() =>
        Assert.Contains("Zeitüberschreitung", FormatProbeRules.Judge(null, null, 30).Reason);

    [Theory]
    [InlineData(2, 30, 1000)]   // zu wenige Bilder
    [InlineData(90, 10, 1000)]  // Bildrate weit unter Angabe
    [InlineData(90, 30, 0)]     // Aufnahme leer
    public void BadReports_Fail(int frames, double fps, long bytes) =>
        Assert.False(FormatProbeRules.Judge(Done(frames, fps, bytes), 0, 30).Ok);

    [Fact]
    public void ErrorInFinishedReport_Fails() =>
        Assert.False(FormatProbeRules.Judge(new FormatProbeReport { Finished = true, Frames = 90, MeasuredFps = 30, RecordedBytes = 1, Error = "x" }, 0, 30).Ok);
}
