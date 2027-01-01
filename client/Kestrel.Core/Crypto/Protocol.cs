using System.Text;
using System.Text.Json;

namespace Kestrel.Core.Crypto;

/// <summary>Plain chat message envelope, sent inside the encrypted packet.</summary>
public sealed class ChatEnvelope
{
    /// <summary>"text", "media_chunk", "contact_request", "contact_remove", "profile",
    /// "profile_request", "group_invite", "group_text", "group_media_chunk" or "group_leave".</summary>
    public string Type { get; set; } = "text";
    public string Body { get; set; } = "";
    public long Timestamp { get; set; }

    // Media chunk fields. One image, video or archive file is split into ordered chunks.
    public string? TransferId { get; set; }
    public int Index { get; set; }
    public int Total { get; set; }
    /// <summary>"image", "video" or "file".</summary>
    public string? Kind { get; set; }
    public string? FileName { get; set; }
    public string? Mime { get; set; }
    public long Size { get; set; }
    public string? Caption { get; set; }
    public byte[]? Data { get; set; }

    // Contact request field. The sender's invite lets the receiver add the sender.
    public Invite? Invite { get; set; }

    // Profile update fields. AvatarId is empty when the sender removed the picture.
    public string? AvatarId { get; set; }
    public byte[]? Avatar { get; set; }
    public long ProfileRevision { get; set; }

    // Group fields. GroupMembers lists every member with their public invite bundle.
    public string? GroupId { get; set; }
    public string? GroupName { get; set; }
    public List<Invite>? GroupMembers { get; set; }
}

/// <summary>
/// Wire packet for the relay. The relay sees only opaque bytes.
/// Layout: "KS" version(1) type(1) payload...
/// Type 1 (PreKey): identity(32) | ephemeral(32) | spk_id(4) | opk_id(4) | ratchet packet
/// Type 2 (Message): ratchet packet
/// </summary>
public static class Protocol
{
    public const byte Version = 1;
    public const byte TypePreKey = 1;
    public const byte TypeMessage = 2;

    public static byte[] BuildPreKeyPacket(X3dhResult x3dh, byte[] ratchetPacket)
    {
        var prefix = Encoding.ASCII.GetBytes("KS");
        var headerLen = 2 + 1 + 1 + 32 + 32 + 4 + 4;
        var packet = new byte[headerLen + ratchetPacket.Length];
        packet[0] = prefix[0];
        packet[1] = prefix[1];
        packet[2] = Version;
        packet[3] = TypePreKey;
        Buffer.BlockCopy(x3dh.IdentityPublic, 0, packet, 4, 32);
        Buffer.BlockCopy(x3dh.EphemeralPublic, 0, packet, 36, 32);
        Bytes.WriteUInt32BE(packet, 68, x3dh.SignedPreKeyId);
        Bytes.WriteUInt32BE(packet, 72, x3dh.OneTimePreKeyId);
        Buffer.BlockCopy(ratchetPacket, 0, packet, headerLen, ratchetPacket.Length);
        return packet;
    }

    public static byte[] BuildMessagePacket(byte[] ratchetPacket)
    {
        var packet = new byte[4 + ratchetPacket.Length];
        packet[0] = (byte)'K';
        packet[1] = (byte)'S';
        packet[2] = Version;
        packet[3] = TypeMessage;
        Buffer.BlockCopy(ratchetPacket, 0, packet, 4, ratchetPacket.Length);
        return packet;
    }

    public static ParsedPacket Parse(byte[] packet)
    {
        if (packet.Length < 4 || packet[0] != 'K' || packet[1] != 'S')
            throw new KestrelCryptoException("not a Kestrel packet");
        if (packet[2] != Version)
            throw new KestrelCryptoException("unknown packet version");
        switch (packet[3])
        {
            case TypeMessage:
                return new ParsedPacket
                {
                    Type = TypeMessage,
                    RatchetPacket = packet[4..],
                };
            case TypePreKey:
                const int headerLen = 4 + 32 + 32 + 4 + 4;
                if (packet.Length <= headerLen) throw new KestrelCryptoException("packet is too short");
                var identity = packet[4..36];
                var ephemeral = packet[36..68];
                var spkId = Bytes.ReadUInt32BE(packet, 68);
                var opkId = Bytes.ReadUInt32BE(packet, 72);
                return new ParsedPacket
                {
                    Type = TypePreKey,
                    IdentityPublic = identity,
                    EphemeralPublic = ephemeral,
                    SignedPreKeyId = spkId,
                    OneTimePreKeyId = opkId,
                    RatchetPacket = packet[headerLen..],
                };
            default:
                throw new KestrelCryptoException("unknown packet type");
        }
    }

    public static byte[] EncodeEnvelope(ChatEnvelope envelope)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(envelope);
        return Padding.Pad(json);
    }

    public static ChatEnvelope DecodeEnvelope(byte[] padded)
    {
        var json = Padding.Unpad(padded);
        ChatEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<ChatEnvelope>(json);
        }
        catch
        {
            throw new KestrelCryptoException("bad message envelope");
        }
        if (envelope is null) throw new KestrelCryptoException("bad message envelope");
        return envelope;
    }
}

public sealed class ParsedPacket
{
    public required byte Type { get; init; }
    public byte[]? IdentityPublic { get; init; }
    public byte[]? EphemeralPublic { get; init; }
    public uint SignedPreKeyId { get; init; }
    public uint OneTimePreKeyId { get; init; }
    public required byte[] RatchetPacket { get; init; }
}
