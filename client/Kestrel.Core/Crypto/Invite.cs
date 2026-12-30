using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kestrel.Core.Crypto;

/// <summary>
/// Invite code that a user shares outside the app (copy/paste or QR).
/// It contains the user ID, mailbox ID and the public prekey bundle.
/// It never contains the mailbox read key.
/// </summary>
public sealed class Invite
{
    public const string Prefix = "kestrel1:";

    [JsonPropertyName("v")] public int Version { get; set; } = 1;
    [JsonPropertyName("n")] public string Name { get; set; } = "";
    [JsonPropertyName("u")] public string UserId { get; set; } = "";
    [JsonPropertyName("m")] public string MailboxId { get; set; } = "";
    [JsonPropertyName("spk")] public string SignedPreKey { get; set; } = "";
    [JsonPropertyName("sigs")] public string SignedPreKeySig { get; set; } = "";
    [JsonPropertyName("spkid")] public uint SignedPreKeyId { get; set; }
    [JsonPropertyName("opk")] public string OneTimePreKey { get; set; } = "";
    [JsonPropertyName("opkid")] public uint OneTimePreKeyId { get; set; }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public string ToCode()
    {
        var json = JsonSerializer.Serialize(this, JsonOpts);
        return Prefix + Base64Url.Encode(Encoding.UTF8.GetBytes(json));
    }

    public static Invite Parse(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new FormatException("Invite code is empty.");
        code = code.Trim();
        if (!code.StartsWith(Prefix, StringComparison.Ordinal))
            throw new FormatException("This is not a Kestrel invite code.");
        Invite? invite;
        try
        {
            var json = Encoding.UTF8.GetString(Base64Url.Decode(code[Prefix.Length..]));
            invite = JsonSerializer.Deserialize<Invite>(json);
        }
        catch
        {
            throw new FormatException("This invite code is damaged.");
        }
        if (invite is null) throw new FormatException("This invite code is damaged.");
        invite.Validate();
        return invite;
    }

    public void Validate()
    {
        Name ??= "";
        if (Version != 1) throw new FormatException("This invite code is from a newer version.");
        if (!Bytes.IsHex32(UserId)) throw new FormatException("Invite code has a bad user ID.");
        if (!Bytes.IsHex32(MailboxId)) throw new FormatException("Invite code has a bad mailbox ID.");
        if (!Bytes.IsHex32(SignedPreKey)) throw new FormatException("Invite code has a bad prekey.");
        if (!Bytes.IsHex32(OneTimePreKey)) throw new FormatException("Invite code has a bad prekey.");
        if (string.IsNullOrEmpty(SignedPreKeySig) || SignedPreKeySig.Length != 128)
            throw new FormatException("Invite code has a bad signature.");
        try { _ = Bytes.HexToBytes(SignedPreKeySig); }
        catch { throw new FormatException("Invite code has a bad signature."); }

        // The signed prekey must be signed by the user ID (Ed25519 identity key).
        var sig = Bytes.HexToBytes(SignedPreKeySig);
        var spk = Bytes.HexToBytes(SignedPreKey);
        var msg = SignedPreKeyMessage(SignedPreKeyId, spk);
        if (!SodiumBox.Verify(sig, msg, Bytes.HexToBytes(UserId)))
            throw new FormatException("Invite code signature is not valid.");
    }

    /// <summary>Bytes signed for the signed prekey: "KestrelSPK1" || id(4 BE) || pubkey(32).</summary>
    public static byte[] SignedPreKeyMessage(uint id, byte[] spkPublic)
    {
        var prefix = Encoding.ASCII.GetBytes("KestrelSPK1");
        var msg = new byte[prefix.Length + 4 + 32];
        Buffer.BlockCopy(prefix, 0, msg, 0, prefix.Length);
        Bytes.WriteUInt32BE(msg, prefix.Length, id);
        Buffer.BlockCopy(spkPublic, 0, msg, prefix.Length + 4, 32);
        return msg;
    }
}

public static class Base64Url
{
    public static string Encode(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Decode(string text)
    {
        text = text.Replace('-', '+').Replace('_', '/');
        switch (text.Length % 4)
        {
            case 2: text += "=="; break;
            case 3: text += "="; break;
            case 1: throw new FormatException("bad base64url");
        }
        return Convert.FromBase64String(text);
    }
}
