using MediaRecorder.Core.Editing;

namespace MediaRecorder.Core.Tests;

public class QuickImagesTests
{
    private static readonly string[] Ext = [".png", ".jpg", ".jpeg"];

    [Fact]
    public void Select_TakesFirstThreeImagesInNaturalOrder()
    {
        var files = new[] { "Bild10.png", "bild2.JPG", "Notiz.txt", "Bild1.jpeg", "Bild3.png", "Film.mp4" };
        Assert.Equal(["Bild1.jpeg", "bild2.JPG", "Bild3.png"], QuickImages.Select(files, Ext));
    }

    [Fact]
    public void Select_FewerImagesThanSlots_ReturnsWhatThereIs()
    {
        Assert.Equal(["a.png"], QuickImages.Select(["a.png", "b.txt"], Ext));
        Assert.Empty(QuickImages.Select([], Ext));
    }

    [Fact]
    public void FromFolder_MissingFolder_IsEmpty()
    {
        Assert.Empty(QuickImages.FromFolder(null, Ext));
        Assert.Empty(QuickImages.FromFolder(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), Ext));
    }

    [Fact]
    public void FromFolder_ReadsTopLevelOnly()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var n in new[] { "c.png", "a.png", "b.txt", "d.jpg", "e.png" })
                File.WriteAllText(Path.Combine(dir.FullName, n), "");
            Directory.CreateDirectory(Path.Combine(dir.FullName, "sub"));
            File.WriteAllText(Path.Combine(dir.FullName, "sub", "0.png"), "");

            var picked = QuickImages.FromFolder(dir.FullName, Ext).Select(Path.GetFileName);
            Assert.Equal(["a.png", "c.png", "d.jpg"], picked);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("a2", "a10", -1)]
    [InlineData("A", "a", 0)]
    [InlineData("x01", "x1", -1)]
    [InlineData("abc", "abd", -1)]
    public void NaturalComparer_Orders(string x, string y, int sign)
    {
        int c = QuickImages.NaturalComparer.Instance.Compare(x, y);
        Assert.Equal(sign, Math.Sign(c));
    }
}
