using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace Kestrel.App;

/// <summary>
/// Decode image files with the bundled SkiaSharp codecs instead of the
/// Windows WIC codecs. JPEG, PNG, GIF, WebP, BMP and TIFF files decode in
/// memory. A preview can be decoded at a smaller width.
/// </summary>
public static class ImageCodec
{
    public static BitmapSource? Decode(byte[] bytes, int maxWidth = 0)
    {
        try
        {
            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            if (codec is null) return null;
            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0) return null;
            // Reject very large images before decoding them (for example a decompression bomb).
            if ((long)info.Width * info.Height > 100_000_000L) return null;

            var targetWidth = info.Width;
            var targetHeight = info.Height;
            if (maxWidth > 0 && targetWidth > maxWidth)
            {
                var scale = (float)maxWidth / targetWidth;
                var scaled = codec.GetScaledDimensions(scale);
                if (scaled.Width > 0 && scaled.Height > 0)
                {
                    targetWidth = scaled.Width;
                    targetHeight = scaled.Height;
                }
            }

            var targetInfo = new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = SKBitmap.Decode(codec, targetInfo);
            if (bitmap is null) return null;

            var bmp = new WriteableBitmap(bitmap.Width, bitmap.Height, 96, 96, PixelFormats.Pbgra32, null);
            bmp.WritePixels(new Int32Rect(0, 0, bitmap.Width, bitmap.Height),
                bitmap.GetPixels(), bitmap.RowBytes * bitmap.Height, bitmap.RowBytes);
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
