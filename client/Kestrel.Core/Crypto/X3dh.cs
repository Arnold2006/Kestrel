namespace Kestrel.Core.Crypto;

/// <summary>Result of an X3DH handshake: the shared secret and associated data.</summary>
public sealed class X3dhResult
{
    public required byte[] SharedSecret { get; init; }
    public required byte[] AssociatedData { get; init; }
    public required byte[] EphemeralPublic { get; init; }
    public required byte[] IdentityPublic { get; init; }
    public required uint SignedPreKeyId { get; init; }
    public required uint OneTimePreKeyId { get; init; }
}

/// <summary>
/// X3DH key agreement (Signal specification) with X25519 keys, Ed25519
/// identities, signed prekey and one one-time prekey.
/// </summary>
public static class X3dh
{
    private const string Info = "KestrelX3DHv1";

    /// <summary>Initiator side (Alice) using Bob's invite bundle.</summary>
    public static (X3dhResult Result, byte[] EphemeralSecret) Initiate(
        byte[] ownEdSecret, byte[] ownEdPublic, Invite bob)
    {
        if (ownEdSecret is null || ownEdSecret.Length != 64 ||
            ownEdPublic is null || ownEdPublic.Length != 32)
            throw new KestrelCryptoException("bad identity key");
        if (bob is null || !Bytes.IsHex32(bob.UserId) ||
            !Bytes.IsHex32(bob.SignedPreKey) || !Bytes.IsHex32(bob.OneTimePreKey))
            throw new KestrelCryptoException("bad invite key");
        var ikA = SodiumBox.EdToX25519Secret(ownEdSecret);
        var ikAPub = SodiumBox.EdToX25519Public(ownEdPublic);
        var ikBPub = SodiumBox.EdToX25519Public(Bytes.HexToBytes(bob.UserId));
        var spkBPub = Bytes.HexToBytes(bob.SignedPreKey);
        var opkBPub = Bytes.HexToBytes(bob.OneTimePreKey);

        var (ekAPub, ekASecret) = SodiumBox.NewExchangeKey();

        var dh1 = SodiumBox.Dh(ikA, spkBPub);
        var dh2 = SodiumBox.Dh(ekASecret, ikBPub);
        var dh3 = SodiumBox.Dh(ekASecret, spkBPub);
        var dh4 = SodiumBox.Dh(ekASecret, opkBPub);

        var sk = DeriveSecret(dh1, dh2, dh3, dh4);
        var ad = Concat(ownEdPublic, Bytes.HexToBytes(bob.UserId));
        var result = new X3dhResult
        {
            SharedSecret = sk,
            AssociatedData = ad,
            EphemeralPublic = ekAPub,
            IdentityPublic = ownEdPublic,
            SignedPreKeyId = bob.SignedPreKeyId,
            OneTimePreKeyId = bob.OneTimePreKeyId,
        };
        return (result, ekASecret);
    }

    /// <summary>Responder side (Bob) using his own identity and prekeys.</summary>
    public static X3dhResult Respond(
        byte[] ownEdSecret, byte[] ownEdPublic,
        byte[] ownSignedPreKeySecret, uint ownSignedPreKeyId,
        byte[] ownOneTimePreKeySecret, uint ownOneTimePreKeyId,
        byte[] theirIdentityPublic, byte[] theirEphemeralPublic,
        uint signedPreKeyId, uint oneTimePreKeyId)
    {
        if (ownEdSecret is null || ownEdSecret.Length != 64 ||
            ownEdPublic is null || ownEdPublic.Length != 32 ||
            ownSignedPreKeySecret is null || ownSignedPreKeySecret.Length != 32 ||
            ownOneTimePreKeySecret is null || ownOneTimePreKeySecret.Length != 32)
            throw new KestrelCryptoException("bad own prekey");
        if (theirIdentityPublic is null || theirIdentityPublic.Length != 32 ||
            theirEphemeralPublic is null || theirEphemeralPublic.Length != 32)
            throw new KestrelCryptoException("bad prekey packet");
        if (signedPreKeyId != ownSignedPreKeyId || oneTimePreKeyId != ownOneTimePreKeyId)
            throw new KestrelCryptoException("prekey id does not match");
        var ikAPubX = SodiumBox.EdToX25519Public(theirIdentityPublic);
        var ikB = SodiumBox.EdToX25519Secret(ownEdSecret);
        var spkB = ownSignedPreKeySecret;
        var opkB = ownOneTimePreKeySecret;

        var dh1 = SodiumBox.Dh(spkB, ikAPubX);
        var dh2 = SodiumBox.Dh(ikB, theirEphemeralPublic);
        var dh3 = SodiumBox.Dh(spkB, theirEphemeralPublic);
        var dh4 = SodiumBox.Dh(opkB, theirEphemeralPublic);

        var sk = DeriveSecret(dh1, dh2, dh3, dh4);
        var ad = Concat(theirIdentityPublic, ownEdPublic);
        return new X3dhResult
        {
            SharedSecret = sk,
            AssociatedData = ad,
            EphemeralPublic = theirEphemeralPublic,
            IdentityPublic = theirIdentityPublic,
            SignedPreKeyId = signedPreKeyId,
            OneTimePreKeyId = oneTimePreKeyId,
        };
    }

    private static byte[] DeriveSecret(params byte[][] dhs)
    {
        // X25519 prefix of 32 0xFF bytes, as in the X3DH specification.
        var ikm = new byte[32 + 32 * dhs.Length];
        Array.Fill(ikm, (byte)0xFF, 0, 32);
        int pos = 32;
        foreach (var dh in dhs)
        {
            Buffer.BlockCopy(dh, 0, ikm, pos, 32);
            pos += 32;
        }
        return Bytes.Hkdf(ikm, new byte[32], Info, 32);
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var c = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, c, 0, a.Length);
        Buffer.BlockCopy(b, 0, c, a.Length, b.Length);
        return c;
    }
}
