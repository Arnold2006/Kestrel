using Kestrel.Core.Storage;
using SkiaSharp;

namespace Kestrel.App;

/// <summary>Make a small square JPEG profile picture from an image the user picked.</summary>
public static class AvatarImage
{
    public const int Size = 256;

    /// <summary>First letter of a name, or ? when the name is empty.</summary>
    public static string InitialOf(string? name)
    {
        var text = (name ?? "").Trim();
        return text.Length == 0 ? "?" : text[..1].ToUpperInvariant();
    }

    /// <summary>Decode, crop to a square, resize and encode as JPEG. Returns null for a bad image.</summary>
    public static byte[]? Prepare(byte[] input)
    {
        if (input is null || input.Length == 0 || input.Length > AvatarLimits.MaxInputBytes) return null;
        try
        {
            using var data = SKData.CreateCopy(input);
            using var codec = SKCodec.Create(data);
            if (codec is null) return null;
            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0) return null;
            // Reject very large images before decoding them (for example a decompression bomb).
            if ((long)info.Width * info.Height > 100_000_000L) return null;
            using var decoded = SKBitmap.Decode(codec);
            if (decoded is null) return null;

            var side = Math.Min(decoded.Width, decoded.Height);
            if (side <= 0) return null;
            var sx = (decoded.Width - side) / 2;
            var sy = (decoded.Height - side) / 2;

            foreach (var size in new[] { Size, 192, 160 })
            {
                using var bitmap = new SKBitmap(size, size, SKColorType.Bgra8888, SKAlphaType.Premul);
                using (var canvas = new SKCanvas(bitmap))
                {
                    canvas.Clear(new SKColor(0x11, 0x14, 0x1C));
                    var src = new SKRect(sx, sy, sx + side, sy + side);
                    var dst = new SKRect(0, 0, size, size);
                    using var paint = new SKPaint { IsAntialias = true };
                    canvas.DrawBitmap(decoded, src, dst, paint);
                    canvas.Flush();
                }
                foreach (var quality in new[] { 85, 75, 65, 55, 45 })
                {
                    using var image = SKImage.FromBitmap(bitmap);
                    using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, quality);
                    if (encoded is null) continue;
                    var bytes = encoded.ToArray();
                    if (bytes.Length > 0 && bytes.Length <= AvatarLimits.MaxBytes && AvatarLimits.IsValidImage(bytes))
                        return bytes;
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }
}
