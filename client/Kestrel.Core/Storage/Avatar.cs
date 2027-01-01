namespace Kestrel.Core.Storage;

/// <summary>Limits and checks for profile pictures. A profile picture is a small square image.</summary>
public static class AvatarLimits
{
    /// <summary>Largest profile picture bytes sent to contacts or stored on disk.</summary>
    public const int MaxBytes = 128 * 1024;

    /// <summary>Largest image file a user can pick before Kestrel makes it smaller.</summary>
    public const int MaxInputBytes = 10 * 1024 * 1024;

    /// <summary>True when the sealed local avatar file exists, opens and holds a valid image.</summary>
    internal static bool IsUsableStoredAvatar(MediaStore? media, string mediaId)
    {
        if (media is null || string.IsNullOrWhiteSpace(mediaId)) return false;
        try { return IsValidImage(media.Read(mediaId)); }
        catch { return false; }
    }

    /// <summary>True when the bytes start with a JPEG, PNG, GIF, WebP, BMP or TIFF header.</summary>
    public static bool IsValidImage(byte[]? data)
    {
        if (data is null || data.Length < 2 || data.Length > MaxBytes) return false;
        if (data[0] == 0xFF && data[1] == 0xD8 && data.Length >= 3 && data[2] == 0xFF) return true; // JPEG
        if (data.Length >= 8 &&
            data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A) return true; // PNG
        if (data.Length >= 6 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F' &&
            data[3] == (byte)'8' && (data[4] == (byte)'7' || data[4] == (byte)'9') && data[5] == (byte)'a') return true; // GIF
        if (data.Length >= 12 && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F' &&
            data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P') return true; // WebP
        if (data[0] == (byte)'B' && data[1] == (byte)'M') return true; // BMP
        if (data.Length >= 4 &&
            ((data[0] == (byte)'I' && data[1] == (byte)'I' && data[2] == 0x2A && data[3] == 0x00) ||
             (data[0] == (byte)'M' && data[1] == (byte)'M' && data[2] == 0x00 && data[3] == 0x2A))) return true; // TIFF
        return false;
    }
}
