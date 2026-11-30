using System;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using MediaRecorder.Core.Sharing;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace MediaRecorder.App.Services.Sharing;

public static class QrImageFactory
{
    /// <summary>QR-Code als Bildquelle für ein Image-Element (UI-Thread).</summary>
    public static async Task<BitmapImage> CreateAsync(string text)
    {
        var png = QrCodeImage.Png(text);
        var bitmap = new BitmapImage();
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(png.AsBuffer());
        stream.Seek(0);
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }
}
