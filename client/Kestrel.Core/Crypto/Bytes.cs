using System.Security.Cryptography;

namespace Kestrel.Core.Crypto;

/// <summary>Small helpers for bytes, hex and key derivation.</summary>
public static class Bytes
{
    public static byte[] HexToBytes(string hex)
    {
        if (hex is null) throw new ArgumentNullException(nameof(hex));
        hex = hex.Trim();
        if (hex.Length % 2 != 0) throw new FormatException("hex length must be even");
        return Convert.FromHexString(hex);
    }

    public static string BytesToHex(byte[] data) => Convert.ToHexString(data).ToLowerInvariant();

    public static byte[] Random(int length)
    {
        var b = new byte[length];
        RandomNumberGenerator.Fill(b);
        return b;
    }

    public static bool IsHex32(string? s)
    {
        if (s is null || s.Length != 64) return false;
        foreach (var c in s)
        {
            var ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!ok) return false;
        }
        return true;
    }

    public static bool FixedEquals(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>HMAC-SHA256.</summary>
    public static byte[] Hmac(byte[] key, byte[] data)
    {
        using var h = new HMACSHA256(key);
        return h.ComputeHash(data);
    }

    /// <summary>HKDF-SHA256 (RFC 5869).</summary>
    public static byte[] Hkdf(byte[] ikm, byte[] salt, string info, int length)
    {
        if (salt.Length == 0) salt = new byte[32];
        var prk = Hmac(salt, ikm);
        var infoBytes = System.Text.Encoding.UTF8.GetBytes(info);
        var result = new byte[length];
        var t = Array.Empty<byte>();
        int pos = 0;
        byte counter = 1;
        while (pos < length)
        {
            var input = new byte[t.Length + infoBytes.Length + 1];
            Buffer.BlockCopy(t, 0, input, 0, t.Length);
            Buffer.BlockCopy(infoBytes, 0, input, t.Length, infoBytes.Length);
            input[^1] = counter++;
            t = Hmac(prk, input);
            var take = Math.Min(t.Length, length - pos);
            Buffer.BlockCopy(t, 0, result, pos, take);
            pos += take;
        }
        return result;
    }

    public static uint ReadUInt32BE(byte[] data, int offset) =>
        ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) | ((uint)data[offset + 2] << 8) | data[offset + 3];

    public static void WriteUInt32BE(byte[] data, int offset, uint value)
    {
        data[offset] = (byte)(value >> 24);
        data[offset + 1] = (byte)(value >> 16);
        data[offset + 2] = (byte)(value >> 8);
        data[offset + 3] = (byte)value;
    }
}
