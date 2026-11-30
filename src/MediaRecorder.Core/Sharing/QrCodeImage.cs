using QRCoder;

namespace MediaRecorder.Core.Sharing;

/// <summary>QR-Code als PNG (schwarz auf weiß mit Ruhezone), damit Smartphones ihn auch vom dunklen Bildschirm lesen.</summary>
public static class QrCodeImage
{
    /// <param name="pixelsPerModule">Kantenlänge eines QR-Punkts in Pixeln.</param>
    public static byte[] Png(string text, int pixelsPerModule = 12)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        using var generator = new QRCodeGenerator();
        // Stufe M: robust genug für Bildschirmfotos, Code bleibt für normale Links klein.
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        return new PngByteQRCode(data).GetGraphic(pixelsPerModule);
    }
}
