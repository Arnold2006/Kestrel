using System.Text;
using Kestrel.Core.Crypto;

namespace Kestrel.Core.Storage;

public sealed record MediaTypeInfo(string Kind, string Mime);

/// <summary>Kind, MIME type and file extension found from the file bytes.</summary>
public sealed record SniffedMedia(string Kind, string Mime, string Extension);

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

    /// <summary>
    /// Find the media kind, MIME type and extension from the first bytes of a file.
    /// Returns false for unknown data. Use this for sealed files with no saved message details.
    /// </summary>
    public static bool TrySniff(byte[]? data, out SniffedMedia media)
    {
        media = new SniffedMedia("", "", "");
        if (data is null || data.Length < 2) return false;

        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            media = new SniffedMedia(ImageKind, "image/jpeg", ".jpg");
            return true;
        }
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
        {
            media = new SniffedMedia(ImageKind, "image/png", ".png");
            return true;
        }
        if (data.Length >= 6 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F' &&
            data[3] == (byte)'8' && (data[4] == (byte)'7' || data[4] == (byte)'9') && data[5] == (byte)'a')
        {
            media = new SniffedMedia(ImageKind, "image/gif", ".gif");
            return true;
        }
        if (data.Length >= 14 && data[0] == (byte)'B' && data[1] == (byte)'M')
        {
            media = new SniffedMedia(ImageKind, "image/bmp", ".bmp");
            return true;
        }
        if (data.Length >= 4 &&
            ((data[0] == (byte)'I' && data[1] == (byte)'I' && data[2] == 42 && data[3] == 0) ||
             (data[0] == (byte)'M' && data[1] == (byte)'M' && data[2] == 0 && data[3] == 42)))
        {
            media = new SniffedMedia(ImageKind, "image/tiff", ".tif");
            return true;
        }
        if (data.Length >= 12 && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F')
        {
            if (data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P')
            {
                media = new SniffedMedia(ImageKind, "image/webp", ".webp");
                return true;
            }
            if (data[8] == (byte)'A' && data[9] == (byte)'V' && data[10] == (byte)'I' && data[11] == (byte)' ')
            {
                media = new SniffedMedia(VideoKind, "video/x-msvideo", ".avi");
                return true;
            }
        }
        if (data.Length >= 12 && data[4] == (byte)'f' && data[5] == (byte)'t' && data[6] == (byte)'y' && data[7] == (byte)'p')
        {
            var quickTime = data[8] == (byte)'q' && data[9] == (byte)'t' && data[10] == (byte)' ' && data[11] == (byte)' ';
            media = quickTime
                ? new SniffedMedia(VideoKind, "video/quicktime", ".mov")
                : new SniffedMedia(VideoKind, "video/mp4", ".mp4");
            return true;
        }
        if (data.Length >= 4 && data[0] == 0x1A && data[1] == 0x45 && data[2] == 0xDF && data[3] == 0xA3)
        {
            media = new SniffedMedia(VideoKind, "video/x-matroska", ".mkv");
            return true;
        }
        if (data.Length >= 8 && data[0] == 0x30 && data[1] == 0x26 && data[2] == 0xB2 && data[3] == 0x75 &&
            data[4] == 0x8E && data[5] == 0x66 && data[6] == 0xCF && data[7] == 0x11)
        {
            media = new SniffedMedia(VideoKind, "video/x-ms-wmv", ".wmv");
            return true;
        }
        if (data.Length >= 4 && data[0] == (byte)'P' && data[1] == (byte)'K' &&
            ((data[2] == 3 && data[3] == 4) || (data[2] == 5 && data[3] == 6)))
        {
            media = new SniffedMedia(FileKind, "application/zip", ".zip");
            return true;
        }
        if (data.Length >= 6 && data[0] == (byte)'R' && data[1] == (byte)'a' && data[2] == (byte)'r' && data[3] == (byte)'!' &&
            data[4] == 0x1A && data[5] == 0x07)
        {
            media = new SniffedMedia(FileKind, "application/vnd.rar", ".rar");
            return true;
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

/// <summary>One local file that passed the checks for sending.</summary>
public sealed record SelectedMediaFile(string Path, string FileName, long Size, string Kind, string Mime);

/// <summary>Checks a file picker selection before any file is sent.</summary>
public static class MediaSelection
{
    /// <summary>Check one file name and size against the media limits.</summary>
    public static bool TryCheckFile(string? fileName, long length, out MediaTypeInfo info, out string error)
    {
        info = new MediaTypeInfo("", "");
        error = "";
        if (string.IsNullOrWhiteSpace(fileName))
            return FailFile(out info, out error, "Kestrel cannot read a file with no name.");
        var name = SafeName(fileName);
        if (!MediaTypes.TryGet(name, out info))
            return FailFile(out info, out error,
                $"\"{name}\" is not a supported file type. Use a common image, video, ZIP or RAR file, or a split part such as name.zip.001.");
        if (length < 0)
            return FailFile(out info, out error, $"Kestrel cannot read \"{name}\".");
        if (length == 0)
            return FailFile(out info, out error, $"\"{name}\" is empty.");
        if (length > MediaLimits.MaxMediaBytes)
            return FailFile(out info, out error,
                $"\"{name}\" is too large. Use a file up to {MediaLimits.MaxMediaMegabytes} MB.");
        return true;
    }

    /// <summary>Check every chosen file. If one file is bad, no file is accepted.</summary>
    public static bool TryCheck(IReadOnlyList<string>? paths, out List<SelectedMediaFile> files, out string error)
    {
        files = new List<SelectedMediaFile>();
        error = "";
        if (paths is null || paths.Count == 0)
            return Fail(out files, out error, "No files were selected.");
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                return Fail(out files, out error, "Kestrel cannot read a file with no path.");
            FileInfo fileInfo;
            try { fileInfo = new FileInfo(path); }
            catch { return Fail(out files, out error, $"Kestrel cannot read \"{SafeName(path)}\"."); }
            if (!fileInfo.Exists)
                return Fail(out files, out error, $"\"{SafeName(path)}\" does not exist.");
            if (!TryCheckFile(fileInfo.Name, fileInfo.Length, out var info, out var fileError))
                return Fail(out files, out error, fileError);
            files.Add(new SelectedMediaFile(path, fileInfo.Name, fileInfo.Length, info.Kind, info.Mime));
        }
        return true;
    }

    private static string SafeName(string? path)
    {
        try { return MediaTypes.CleanFileName(Path.GetFileName(path)); }
        catch { return "file"; }
    }

    private static bool Fail(out List<SelectedMediaFile> files, out string error, string message)
    {
        files = new List<SelectedMediaFile>();
        error = message;
        return false;
    }

    private static bool FailFile(out MediaTypeInfo info, out string error, string message)
    {
        info = new MediaTypeInfo("", "");
        error = message;
        return false;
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

/// <summary>One sealed media file in the user's media folder.</summary>
public sealed record MediaFileInfo(string MediaId, long SealedLength, DateTime LastWriteTimeUtc);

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

    /// <summary>List all sealed media files in this user folder, newest first. Bad names and temp files are skipped.</summary>
    public IReadOnlyList<MediaFileInfo> ListFiles()
    {
        var files = new List<MediaFileInfo>();
        try
        {
            if (!Directory.Exists(_dir)) return files;
            foreach (var path in Directory.EnumerateFiles(_dir, "*.kmedia", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (!IsValidMediaId(name)) continue;
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists) continue;
                    files.Add(new MediaFileInfo(name.ToLowerInvariant(), info.Length, info.LastWriteTimeUtc));
                }
                catch
                {
                    // Skip a file that cannot be read now.
                }
            }
        }
        catch
        {
            // A missing or unreadable folder has no media files.
        }
        return files
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ThenBy(f => f.MediaId, StringComparer.Ordinal)
            .ToList();
    }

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
