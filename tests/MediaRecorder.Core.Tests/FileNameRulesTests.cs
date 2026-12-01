using MediaRecorder.Core.Recording;

namespace MediaRecorder.Core.Tests;

public class FileNameRulesTests
{
    private static readonly DateTime T = new(2026, 12, 1, 9, 41, 5);

    [Theory]
    [InlineData("Konzert", "Konzert")]
    [InlineData("  Konzert 2026  ", "Konzert 2026")]
    [InlineData("A:B/C\\D", "A_B_C_D")]
    [InlineData("Was?*<>|\"", "Was______")]
    [InlineData("Probe...", "Probe")]
    [InlineData("Probe. . ", "Probe")]
    [InlineData("Tab\tZeile\n", "Tab_Zeile_")]
    [InlineData("Übung äöü ß – é", "Übung äöü ß – é")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("...", "")]
    public void Sanitize_ReplacesInvalidAndTrims(string input, string expected) =>
        Assert.Equal(expected, FileNameRules.Sanitize(input));

    [Theory]
    [InlineData("CON")]
    [InlineData("con")]
    [InlineData("NUL")]
    [InlineData("Aux")]
    [InlineData("COM1")]
    [InlineData("LPT9")]
    [InlineData("nul.txt")]
    [InlineData("CON ")]
    public void ReservedNames_AreDetected(string name) => Assert.True(FileNameRules.IsReservedName(name));

    [Theory]
    [InlineData("CONSOLE")]
    [InlineData("Concert")]
    [InlineData("COM10")]
    [InlineData("NUL_1")]
    public void SimilarNames_AreNotReserved(string name) => Assert.False(FileNameRules.IsReservedName(name));

    [Fact]
    public void Sanitize_PrefixesReservedNames()
    {
        Assert.Equal("_CON", FileNameRules.Sanitize("CON"));
        Assert.Equal("_nul", FileNameRules.Sanitize("nul..."));
    }

    [Fact]
    public void ProjectName_IsCutToMaxLength()
    {
        var clean = FileNameRules.SanitizeProjectName(new string('x', 200));
        Assert.Equal(FileNameRules.MaxProjectNameLength, clean.Length);
    }

    [Fact]
    public void ProjectName_CutDoesNotEndWithDot()
    {
        var name = new string('x', FileNameRules.MaxProjectNameLength - 1) + ".yyy";
        Assert.False(FileNameRules.SanitizeProjectName(name).EndsWith('.'));
    }

    [Fact]
    public void RemoveInvalidChars_KeepsTrailingSpaceWhileTyping() =>
        Assert.Equal("Mein ", FileNameRules.RemoveInvalidChars("Me:in "));

    [Fact]
    public void FindInvalidChars_ListsEachOnce() =>
        Assert.Equal(new[] { ':', '?' }, FileNameRules.FindInvalidChars("a:b:c?"));

    [Fact]
    public void Describe_NullWhenFine()
    {
        Assert.Null(FileNameRules.DescribeProjectNameChange("Konzert 2026"));
        Assert.Null(FileNameRules.DescribeProjectNameChange(""));
        Assert.Null(FileNameRules.DescribeProjectNameChange(null));
    }

    [Fact]
    public void Describe_NamesProblems()
    {
        Assert.Contains(":", FileNameRules.DescribeProjectNameChange("A:B"));
        Assert.Contains("reserviert", FileNameRules.DescribeProjectNameChange("CON"));
        Assert.Contains("Punkte", FileNameRules.DescribeProjectNameChange("Probe."));
        Assert.Contains("gekürzt", FileNameRules.DescribeProjectNameChange(new string('x', 120)));
    }

    // ------------------------------------------------------------ Dateiname der Aufnahme

    [Fact]
    public void NoProject_UsesPattern()
    {
        var o = new RecordingOptions();
        Assert.Equal("Aufnahme_2026-12-01_09-41-05", o.BuildFileName(now: T));
    }

    [Fact]
    public void Project_ReplacesDefaultPrefix()
    {
        var o = new RecordingOptions { ProjectName = "Konzert Halle 3" };
        Assert.Equal("Konzert Halle 3_2026-12-01_09-41-05", o.BuildFileName(now: T));
    }

    [Fact]
    public void Project_IsSanitized()
    {
        var o = new RecordingOptions { ProjectName = "Probe: Teil 1/2?." };
        Assert.Equal("Probe_ Teil 1_2__2026-12-01_09-41-05", o.BuildFileName(now: T));
    }

    [Fact]
    public void ReservedProject_GetsPrefix()
    {
        var o = new RecordingOptions { ProjectName = "CON" };
        Assert.Equal("_CON_2026-12-01_09-41-05", o.BuildFileName(now: T));
    }

    [Fact]
    public void PatternWithProjectPlaceholder_IsRespected()
    {
        var o = new RecordingOptions { ProjectName = "Show", FileNamePattern = "{date}_{project}_{device}" };
        Assert.Equal("2026-12-01_Show_Cam", o.BuildFileName("Cam", T));
    }

    [Fact]
    public void PatternWithProjectPlaceholder_EmptyProject_DropsSeparator()
    {
        var o = new RecordingOptions { FileNamePattern = "{project}_{date}_{time}" };
        Assert.Equal("2026-12-01_09-41-05", o.BuildFileName(now: T));
    }

    [Fact]
    public void DotsOnlyProject_FallsBackToPattern()
    {
        var o = new RecordingOptions { ProjectName = "..." };
        Assert.Equal("Aufnahme_2026-12-01_09-41-05", o.BuildFileName(now: T));
    }

    [Fact]
    public void BuildFilePath_NeverOverwrites()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mr-fn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var o = new RecordingOptions { OutputFolder = dir, ProjectName = "Show" };
            var first = o.BuildFilePath("mp4", now: T);
            Assert.Equal(Path.Combine(dir, "Show_2026-12-01_09-41-05.mp4"), first);
            File.WriteAllText(first, "");
            Assert.Equal(Path.Combine(dir, "Show_2026-12-01_09-41-05_2.mp4"), o.BuildFilePath(".mp4", now: T));
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class ExportFileNameTests
{
    private static readonly DateTime T = new(2026, 12, 1, 11, 56, 0);

    [Fact]
    public void WithProject_HasReadyTag() =>
        Assert.Equal("Konzert Stadthalle_rdy_2026-12-01_11-56-00",
            new RecordingOptions { ProjectName = "Konzert Stadthalle" }.BuildExportFileName(T));

    [Fact]
    public void WithoutProject_KeepsSchnitt() =>
        Assert.Equal("Schnitt_2026-12-01_11-56-00", new RecordingOptions().BuildExportFileName(T));

    [Fact]
    public void Project_IsSanitized() =>
        Assert.Equal("_CON_rdy_2026-12-01_11-56-00", new RecordingOptions { ProjectName = "CON." }.BuildExportFileName(T));

    [Fact]
    public void UniquePath_AddsCounter()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mr-ex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var first = RecordingOptions.UniquePath(dir, "A_rdy", ".mp4");
            Assert.Equal(Path.Combine(dir, "A_rdy.mp4"), first);
            File.WriteAllText(first, "");
            Assert.Equal(Path.Combine(dir, "A_rdy_2.mp4"), RecordingOptions.UniquePath(dir, "A_rdy", "mp4"));
        }
        finally { Directory.Delete(dir, true); }
    }
}
