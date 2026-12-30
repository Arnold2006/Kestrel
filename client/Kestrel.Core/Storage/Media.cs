using System.Text;
using Kestrel.Core.Crypto;

namespace Kestrel.Core.Storage;

public sealed record MediaTypeInfo(string Kind, string Mime);

/// <summary>File types for image, video and archive messages, and limits for one media file.
/// Archive messages are ZIP or RAR files. Split parts with numbers 001 to 999
/// (name.zip.001, name.rar.001, name.7z.001, name.mp4.001, name.001) are files too.</summary>
public static class MediaTypes
{
    public const string ImageKind = "image";
    public const string VideoKind = "video";
    public const string FileKind = "file";

    /// <summary>MIME type for a plain split part such as name.001 or name.7z.001.</summary>
    public const string SplitPartMime = "application/octet-stream";

    /// <summary>File picker patterns for split parts 001 to 999. Windows * also matches dots.</summary>
    public const string SplitPartPickerPatterns = "*.0??;*.1??;*.2??;*.3??;*.4??;*.5??;*.6??;*.7??;*.8??;*.9??";

    /// <summary>Title word for a message kind.</summary>
    public static string DisplayName(string? kind) => kind switch
    {
        VideoKind => "Video",
        FileKind => "File",
        _ => "Image",
    };

    private static readonly Dictionary<string, MediaTypeInfo> ByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = new(ImageKind, "image/jpeg"),
        [".jpeg"] = new(ImageKind, "image/jpeg"),
        [".png"] = new(ImageKind, "image/png"),
        [".gif"] = new(ImageKind, "image/gif"),
        [".bmp"] = new(ImageKind, "image/bmp"),
        [".webp"] = new(ImageKind, "image/webp"),
        [".tif"] = new(ImageKind, "image/tiff"),
        [".tiff"] = new(ImageKind, "image/tiff"),
        [".mp4"] = new(VideoKind, "video/mp4"),
        [".m4v"] = new(VideoKind, "video/mp4"),
        [".mov"] = new(VideoKind, "video/quicktime"),
        [".wmv"] = new(VideoKind, "video/x-ms-wmv"),
        [".webm"] = new(VideoKind, "video/webm"),
        [".mkv"] = new(VideoKind, "video/x-matroska"),
        [".avi"] = new(VideoKind, "video/x-msvideo"),
        [".zip"] = new(FileKind, "application/zip"),
        [".rar"] = new(FileKind, "application/vnd.rar"),
    };

    /// <summary>Read the media kind and MIME type from the file extension.
    /// Split archive parts such as name.zip.001, name.rar.001 or name.001 are files.</summary>
    public static bool TryGet(string? fileName, out MediaTypeInfo info)
    {
        info = new MediaTypeInfo("", "");
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        string name;
        string ext;
        try
        {
            name = Path.GetFileName(fileName);
            ext = Path.GetExtension(name);
        }
        catch { return false; }
        if (string.IsNullOrEmpty(ext)) return false;
        if (ByExtension.TryGetValue(ext, out var found))
        {
            info = found;
            return true;
        }
        if (!TryGetSplitPart(name, out _, out var part)) return false;
        info = part;
        return true;
    }

    /// <summary>
    /// Read a split part name: name.zip.001 is a ZIP part, name.rar.001 is a RAR part,
    /// and any other name.001 to name.999 is a plain split file part.
    /// </summary>
    private static bool TryGetSplitPart(string name, out string baseExt, out MediaTypeInfo info)
    {
        baseExt = "";
        info = new MediaTypeInfo(FileKind, SplitPartMime);
        string ext;
        try { ext = Path.GetExtension(name); } catch { return false; }
        if (!IsVolumeExtension(ext) || name.Length <= ext.Length) return false;
        try { baseExt = Path.GetExtension(name[..^ext.Length]); } catch { /* keep empty */ }
        if (string.Equals(baseExt, ".rar", StringComparison.OrdinalIgnoreCase))
            info = ByExtension[".rar"];
        else if (string.Equals(baseExt, ".zip", StringComparison.OrdinalIgnoreCase))
            info = ByExtension[".zip"];
        return true;
    }

    /// <summary>True for a split part number from .001 to .999.</summary>
    private static bool IsVolumeExtension(string ext)
    {
        if (ext.Length != 4 || ext[0] != '.') return false;
        var number = 0;
        for (var i = 1; i < 4; i++)
        {
            var c = ext[i];
            if (c < '0' || c > '9') return false;
            number = number * 10 + (c - '0');
        }
        return number >= 1;
    }

    /// <summary>Keep the whole split part suffix (.zip.001 or .rar.001) when a long name is cut.</summary>
    private static string ExtensionToKeep(string name)
    {
        var ext = Path.GetExtension(name);
        if (ext.Length > 12) return "";
        if (TryGetSplitPart(name, out var baseExt, out _) &&
            (string.Equals(baseExt, ".zip", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(baseExt, ".rar", StringComparison.OrdinalIgnoreCase)) &&
            baseExt.Length + ext.Length <= 12)
            return baseExt + ext;
        return ext;
    }

    public static bool IsAllowed(string? kind, string? mime)
    {
        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(mime)) return false;
        if (kind == FileKind && mime == SplitPartMime) return true;
        foreach (var t in ByExtension.Values)
        {
            if (t.Kind == kind && t.Mime == mime) return true;
        }
        return false;
    }

    /// <summary>Keep only the file name part, without path or control characters. Use it for display only.</summary>
    public static string CleanFileName(string? name)
    {
        var s = (name ?? "").Trim();
        try { s = Path.GetFileName(s); } catch { /* keep the text */ }
        var sb = new StringBuilder();
        foreach (var ch in s)
        {
            if (char.IsControl(ch)) continue;
            if (ch == '/' || ch == '\\' || ch == ':' || ch == '*' || ch == '?' || ch == '"' || ch == '<' || ch == '>' || ch == '|')
                continue;
            sb.Append(ch);
        }
        s = sb.ToString().Trim();
        if (s.Length == 0) return "media";
        if (s.Length > 120)
        {
            var ext = ExtensionToKeep(s);
            var stemLen = Math.Max(1, 120 - ext.Length);
            s = s[..stemLen] + ext;
        }
        return s;
    }
}

public static class MediaLimits
{
    /// <summary>Largest file, in whole megabytes, that a user can send in one message.</summary>
    public const int MaxMediaMegabytes = 500;

    /// <summary>Largest file a user can send in one message.</summary>
    public const long MaxMediaBytes = MaxMediaMegabytes * 1024L * 1024;

    /// <summary>Raw bytes in one encrypted transfer packet. One packet stays below the server 1 MiB limit.</summary>
    public const int ChunkBytes = 600 * 1024;

    /// <summary>Most chunks a file at <see cref="MaxMediaBytes"/> needs.</summary>
    public const int MaxChunks = (int)((MaxMediaBytes + ChunkBytes - 1) / ChunkBytes);

    /// <summary>Wait time before a full receiver mailbox is tried again.</summary>
    public const int MailboxFullRetrySeconds = 3;
}

public sealed class MediaStoreException : Exception
{
    public MediaStoreException(string message) : base(message) { }
}

/// <summary>
/// Encrypted media files kept inside the user's folder:
/// &lt;user folder&gt;\media\&lt;mediaId&gt;.kmedia. The key comes from the
/// account read key and the media ID through HKDF-SHA256. The file is sealed
/// with XChaCha20-Poly1305. Nothing is written to the Windows temp folder.
/// </summary>
public sealed class MediaStore
{
    private readonly string _dir;
    private readonly byte[] _readKey;

    public string Folder => _dir;

    public MediaStore(string dataDir, string readKeyHex)
    {
        _readKey = Bytes.HexToBytes(readKeyHex);
        if (_readKey.Length != 32) throw new ArgumentException("Bad read key.");
        _dir = Path.Combine(dataDir, "media");
    }

    public static bool IsValidMediaId(string? mediaId)
    {
        if (mediaId is null || mediaId.Length != 32) return false;
        foreach (var c in mediaId)
        {
            var ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!ok) return false;
        }
        return true;
    }

    private static byte[] KeyFor(byte[] readKey, string mediaId) =>
        Bytes.Hkdf(readKey, Encoding.UTF8.GetBytes(mediaId), "KestrelMediaV1", 32);

    private static byte[] AadFor(string mediaId) =>
        Encoding.UTF8.GetBytes("KestrelMediaV1:" + mediaId);

    private string PathFor(string mediaId)
    {
        if (!IsValidMediaId(mediaId)) throw new ArgumentException("Bad media ID.");
        return Path.Combine(_dir, mediaId.ToLowerInvariant() + ".kmedia");
    }

    public bool Exists(string mediaId) => File.Exists(PathFor(mediaId));

    public void Save(string mediaId, byte[] plaintext)
    {
        if (plaintext is null) throw new ArgumentNullException(nameof(plaintext));
        var path = PathFor(mediaId);
        Directory.CreateDirectory(_dir);
        var key = KeyFor(_readKey, mediaId);
        var sealedBytes = SodiumBox.Seal(key, plaintext, AadFor(mediaId));
        var tmp = path + ".tmp-" + Bytes.BytesToHex(Bytes.Random(6));
        try
        {
            File.WriteAllBytes(tmp, sealedBytes);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
        }
    }

    /// <summary>Delete the sealed media file from the user folder. A missing file is not an error.</summary>
    public void Delete(string mediaId)
    {
        var path = PathFor(mediaId);
        if (File.Exists(path)) File.Delete(path);
    }

    public byte[] Read(string mediaId)
    {
        var path = PathFor(mediaId);
        if (!File.Exists(path)) throw new MediaStoreException("The media file is missing from this user folder.");
        var blob = File.ReadAllBytes(path);
        var key = KeyFor(_readKey, mediaId);
        try
        {
            return SodiumBox.Open(key, blob, AadFor(mediaId));
        }
        catch (KestrelCryptoException)
        {
            throw new MediaStoreException("The media file is damaged.");
        }
    }
}
