namespace Kestrel.Core.Crypto;

/// <summary>
/// Pads message bytes to fixed size buckets so the relay cannot learn the
/// exact length of a message. Format: 4-byte big-endian length, data, zeros.
/// </summary>
public static class Padding
{
    public const int Bucket = 256;
    /// <summary>One envelope can hold a media chunk. The sealed packet stays below the 1 MiB server limit.</summary>
    public const int MaxMessageBytes = 900 * 1024;

    public static byte[] Pad(byte[] data)
    {
        if (data.Length > MaxMessageBytes) throw new ArgumentException("message is too long");
        var total = 4 + data.Length;
        var padded = ((total + Bucket - 1) / Bucket) * Bucket;
        var outBytes = new byte[padded];
        Bytes.WriteUInt32BE(outBytes, 0, (uint)data.Length);
        Buffer.BlockCopy(data, 0, outBytes, 4, data.Length);
        return outBytes;
    }

    public static byte[] Unpad(byte[] padded)
    {
        if (padded.Length < 4 || padded.Length % Bucket != 0)
            throw new FormatException("bad padded length");
        var len = Bytes.ReadUInt32BE(padded, 0);
        if (len > (uint)(padded.Length - 4) || len > MaxMessageBytes)
            throw new FormatException("bad padded length field");
        var data = new byte[len];
        Buffer.BlockCopy(padded, 4, data, 0, (int)len);
        return data;
    }
}
