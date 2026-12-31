using System.Text.Json.Serialization;

namespace Kestrel.Core.Crypto;

/// <summary>
/// Double Ratchet state for one contact. All byte arrays are hex strings
/// when serialized so the vault can store them as JSON.
/// </summary>
public sealed class RatchetState
{
    public string RootKey { get; set; } = "";
    public string DhSelfSecret { get; set; } = "";
    public string DhSelfPublic { get; set; } = "";
    public string? DhRemotePublic { get; set; }
    public string? SendChainKey { get; set; }
    public string? RecvChainKey { get; set; }
    public uint SendCount { get; set; }
    public uint RecvCount { get; set; }
    public uint PrevSendCount { get; set; }
    public string AssociatedData { get; set; } = "";
    /// <summary>Skipped message keys: "remoteDhHex:count" -> message key hex.</summary>
    public Dictionary<string, string> SkippedKeys { get; set; } = new();

    [JsonIgnore] public bool HasSendChain => SendChainKey is not null;

    public RatchetState Clone()
    {
        return new RatchetState
        {
            RootKey = RootKey,
            DhSelfSecret = DhSelfSecret,
            DhSelfPublic = DhSelfPublic,
            DhRemotePublic = DhRemotePublic,
            SendChainKey = SendChainKey,
            RecvChainKey = RecvChainKey,
            SendCount = SendCount,
            RecvCount = RecvCount,
            PrevSendCount = PrevSendCount,
            AssociatedData = AssociatedData,
            SkippedKeys = new Dictionary<string, string>(SkippedKeys),
        };
    }
}

/// <summary>Ratchet header: sender ratchet public key, previous chain count, message number.</summary>
public readonly struct RatchetHeader
{
    public const int Length = 32 + 4 + 4;
    public byte[] DhPublic { get; init; }
    public uint PrevCount { get; init; }
    public uint Number { get; init; }

    public byte[] ToBytes()
    {
        var b = new byte[Length];
        Buffer.BlockCopy(DhPublic, 0, b, 0, 32);
        Bytes.WriteUInt32BE(b, 32, PrevCount);
        Bytes.WriteUInt32BE(b, 36, Number);
        return b;
    }

    public static RatchetHeader Parse(byte[] data)
    {
        if (data.Length != Length) throw new KestrelCryptoException("bad header");
        var dh = new byte[32];
        Buffer.BlockCopy(data, 0, dh, 0, 32);
        return new RatchetHeader
        {
            DhPublic = dh,
            PrevCount = Bytes.ReadUInt32BE(data, 32),
            Number = Bytes.ReadUInt32BE(data, 36),
        };
    }
}

/// <summary>
/// Double Ratchet (Signal specification): symmetric chain ratchet plus
/// Diffie-Hellman ratchet. Packets are XChaCha20-Poly1305 with the header
/// bound as associated data.
/// </summary>
public static class DoubleRatchet
{
    private const string RootInfo = "KestrelRatchetRK1";
    // A high-priority message can arrive before a full mailbox of file chunks.
    // The default server mailbox holds 10,000 packets, so keep room to skip a full queue.
    private const int MaxSkip = 10500;

    /// <summary>Initiator: x3dh secret plus the responder's signed prekey public key.</summary>
    public static RatchetState InitInitiator(X3dhResult x3dh, byte[] responderSignedPreKeyPublic)
    {
        var (selfPub, selfSecret) = SodiumBox.NewExchangeKey();
        var (rk, cks) = KdfRootKey(x3dh.SharedSecret, SodiumBox.Dh(selfSecret, responderSignedPreKeyPublic));
        return new RatchetState
        {
            RootKey = Bytes.BytesToHex(rk),
            DhSelfSecret = Bytes.BytesToHex(selfSecret),
            DhSelfPublic = Bytes.BytesToHex(selfPub),
            DhRemotePublic = Bytes.BytesToHex(responderSignedPreKeyPublic),
            SendChainKey = Bytes.BytesToHex(cks),
            RecvChainKey = null,
            SendCount = 0,
            RecvCount = 0,
            PrevSendCount = 0,
            AssociatedData = Bytes.BytesToHex(x3dh.AssociatedData),
        };
    }

    /// <summary>Responder: uses his signed prekey pair as the first ratchet key.</summary>
    public static RatchetState InitResponder(X3dhResult x3dh, byte[] ownSignedPreKeySecret, byte[] ownSignedPreKeyPublic)
    {
        return new RatchetState
        {
            RootKey = Bytes.BytesToHex(x3dh.SharedSecret),
            DhSelfSecret = Bytes.BytesToHex(ownSignedPreKeySecret),
            DhSelfPublic = Bytes.BytesToHex(ownSignedPreKeyPublic),
            DhRemotePublic = null,
            SendChainKey = null,
            RecvChainKey = null,
            SendCount = 0,
            RecvCount = 0,
            PrevSendCount = 0,
            AssociatedData = Bytes.BytesToHex(x3dh.AssociatedData),
        };
    }

    /// <summary>Encrypt one message. Returns the new state and the packet bytes.</summary>
    public static (RatchetState State, byte[] Packet) Encrypt(RatchetState state, byte[] plaintext)
    {
        if (state.SendChainKey is null)
            throw new KestrelCryptoException("ratchet is not ready to send");
        var next = state.Clone();
        var ck = Bytes.HexToBytes(next.SendChainKey!);
        var (mk, nextCk) = KdfChainKey(ck);
        next.SendChainKey = Bytes.BytesToHex(nextCk);
        var header = new RatchetHeader
        {
            DhPublic = Bytes.HexToBytes(next.DhSelfPublic),
            PrevCount = next.PrevSendCount,
            Number = next.SendCount,
        };
        next.SendCount++;
        var headerBytes = header.ToBytes();
        var ad = Concat(Bytes.HexToBytes(next.AssociatedData), headerBytes);
        var sealedBytes = SodiumBox.Seal(mk, plaintext, ad);
        var packet = new byte[headerBytes.Length + sealedBytes.Length];
        Buffer.BlockCopy(headerBytes, 0, packet, 0, headerBytes.Length);
        Buffer.BlockCopy(sealedBytes, 0, packet, headerBytes.Length, sealedBytes.Length);
        return (next, packet);
    }

    /// <summary>Try to decrypt one packet. State changes only on success.</summary>
    public static (RatchetState State, byte[] Plaintext) Decrypt(RatchetState state, byte[] packet)
    {
        if (packet.Length < RatchetHeader.Length + SodiumBox.NonceBytes + SodiumBox.MacBytes)
            throw new KestrelCryptoException("packet is too short");
        var headerBytes = new byte[RatchetHeader.Length];
        Buffer.BlockCopy(packet, 0, headerBytes, 0, headerBytes.Length);
        var header = RatchetHeader.Parse(headerBytes);
        var sealedBytes = new byte[packet.Length - RatchetHeader.Length];
        Buffer.BlockCopy(packet, RatchetHeader.Length, sealedBytes, 0, sealedBytes.Length);
        var ad = Concat(Bytes.HexToBytes(state.AssociatedData), headerBytes);
        var next = state.Clone();
        var dhPubHex = Bytes.BytesToHex(header.DhPublic);

        // Keys from messages that arrived out of order.
        var skipId = dhPubHex + ":" + header.Number;
        if (next.SkippedKeys.TryGetValue(skipId, out var skippedHex))
        {
            var pt = SodiumBox.Open(Bytes.HexToBytes(skippedHex), sealedBytes, ad);
            next.SkippedKeys.Remove(skipId);
            return (next, pt);
        }

        if (next.DhRemotePublic != dhPubHex)
        {
            SkipMessageKeys(next, header.PrevCount);
            DhRatchet(next, header.DhPublic);
        }
        SkipMessageKeys(next, header.Number);
        if (next.RecvChainKey is null)
            throw new KestrelCryptoException("no receive chain");
        if (header.Number < next.RecvCount)
            throw new KestrelCryptoException("message key is used");
        if (header.Number != next.RecvCount)
            throw new KestrelCryptoException("message number out of order");

        var ck = Bytes.HexToBytes(next.RecvChainKey!);
        var (mk, nextCk) = KdfChainKey(ck);
        var plaintext = SodiumBox.Open(mk, sealedBytes, ad);
        next.RecvChainKey = Bytes.BytesToHex(nextCk);
        next.RecvCount++;
        return (next, plaintext);
    }

    private static void SkipMessageKeys(RatchetState state, uint until)
    {
        if (state.RecvChainKey is null) return;
        if (until < state.RecvCount) return;
        if (until - state.RecvCount > MaxSkip)
            throw new KestrelCryptoException("too many skipped messages");
        if (state.SkippedKeys.Count + (until - state.RecvCount) > MaxSkip)
            throw new KestrelCryptoException("too many skipped messages");
        var ck = Bytes.HexToBytes(state.RecvChainKey!);
        while (state.RecvCount < until)
        {
            var (mk, nextCk) = KdfChainKey(ck);
            state.SkippedKeys[state.DhRemotePublic + ":" + state.RecvCount] = Bytes.BytesToHex(mk);
            ck = nextCk;
            state.RecvCount++;
        }
        state.RecvChainKey = Bytes.BytesToHex(ck);
    }

    private static void DhRatchet(RatchetState state, byte[] remotePublic)
    {
        state.PrevSendCount = state.SendCount;
        state.SendCount = 0;
        state.RecvCount = 0;
        state.DhRemotePublic = Bytes.BytesToHex(remotePublic);

        var dhOut = SodiumBox.Dh(Bytes.HexToBytes(state.DhSelfSecret), remotePublic);
        var (rk1, ckr) = KdfRootKey(Bytes.HexToBytes(state.RootKey), dhOut);
        state.RootKey = Bytes.BytesToHex(rk1);
        state.RecvChainKey = Bytes.BytesToHex(ckr);

        var (newPub, newSecret) = SodiumBox.NewExchangeKey();
        state.DhSelfPublic = Bytes.BytesToHex(newPub);
        state.DhSelfSecret = Bytes.BytesToHex(newSecret);
        var dhOut2 = SodiumBox.Dh(newSecret, remotePublic);
        var (rk2, cks) = KdfRootKey(rk1, dhOut2);
        state.RootKey = Bytes.BytesToHex(rk2);
        state.SendChainKey = Bytes.BytesToHex(cks);
    }

    private static (byte[] RootKey, byte[] ChainKey) KdfRootKey(byte[] rootKey, byte[] dhOut)
    {
        var okm = Bytes.Hkdf(dhOut, rootKey, RootInfo, 64);
        var rk = new byte[32];
        var ck = new byte[32];
        Buffer.BlockCopy(okm, 0, rk, 0, 32);
        Buffer.BlockCopy(okm, 32, ck, 0, 32);
        return (rk, ck);
    }

    private static (byte[] MessageKey, byte[] ChainKey) KdfChainKey(byte[] chainKey)
    {
        var mk = Bytes.Hmac(chainKey, new byte[] { 0x01 });
        var ck = Bytes.Hmac(chainKey, new byte[] { 0x02 });
        return (mk, ck);
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var c = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, c, 0, a.Length);
        Buffer.BlockCopy(b, 0, c, a.Length, b.Length);
        return c;
    }
}
