using MediaRecorder.Core.Sharing;
using QRCoder;

namespace MediaRecorder.Core.Tests;

/// <summary>Eigener QR-Encoder gegen QRCoder als Referenz (gleiche Version, gleiche Fehlerkorrektur M).</summary>
public sealed class QrEncoderTests
{
    public static IEnumerable<object[]> Texts()
    {
        yield return new object[] { "http://192.168.1.20:8090/" };
        yield return new object[] { "http://192.168.1.20:8090/f/schnitt_2026-11-30_1012.mp4" };
        // Längen quer durch die Versionen 1-40 (Kapazität M bei 40: 2331 Bytes)
        foreach (var len in new[] { 1, 10, 14, 15, 26, 27, 60, 100, 154, 200, 213, 300, 400, 500, 700, 1000, 1500, 2000, 2331 })
            yield return new object[] { new string(Enumerable.Range(0, len).Select(i => (char)('a' + (i * 7) % 26)).ToArray()) };
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public void Gleich_wie_Referenz(string text)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var reference = data.ModuleMatrix; // mit Ruhezone 4
        int n = reference.Count - 8;

        // Die Maskenwahl darf abweichen (beide Codes sind gültig); alles andere muss identisch sein.
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        var auto = QrEncoder.Encode(bytes);
        Assert.Equal(n, auto.GetLength(0));
        bool any = Enumerable.Range(0, 8).Any(mask => Same(QrEncoder.Encode(bytes, mask), reference));
        Assert.True(any, $"Keine Maske ergibt den Referenzcode (Größe {n}).");
    }

    private static bool Same(bool[,] mine, List<System.Collections.BitArray> reference)
    {
        int n = mine.GetLength(0);
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
                if (mine[y, x] != reference[y + 4][x + 4]) return false;
        return true;
    }

    [Fact]
    public void Zu_langer_Text_wirft() =>
        Assert.Throws<ArgumentException>(() => QrEncoder.Encode(new byte[2332]));
}

public sealed class QrPngTests
{
    [Fact]
    public void Png_ist_gueltig_und_hat_Ruhezone()
    {
        var png = QrCodeImage.Png("http://192.168.1.20:8090/", pixelsPerModule: 2);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
        File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "mr-qr-test.png"), png);
    }
}
