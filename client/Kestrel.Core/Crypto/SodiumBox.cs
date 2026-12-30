using Sodium;

namespace Kestrel.Core.Crypto;

public sealed class KestrelCryptoException : Exception
{
    public KestrelCryptoException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>Thin wrapper around libsodium with length checks.</summary>
public static class SodiumBox
{
    public const int KeyBytes = 32;
    public const int NonceBytes = 24;
    public const int MacBytes = 16;

    /// <summary>Create an Ed25519 signing key pair.</summary>
    public static (byte[] PublicKey, byte[] SecretKey) NewIdentity()
    {
        var kp = PublicKeyAuth.GenerateKeyPair();
        return (kp.PublicKey, kp.PrivateKey);
    }

    /// <summary>Create an X25519 key pair for key exchange.</summary>
    public static (byte[] PublicKey, byte[] SecretKey) NewExchangeKey()
    {
        var secret = Bytes.Random(32);
        var pub = ScalarMult.Base(secret);
        return (pub, secret);
    }

    public static byte[] Sign(byte[] message, byte[] edSecretKey) =>
        PublicKeyAuth.SignDetached(message, edSecretKey);

    public static bool Verify(byte[] signature, byte[] message, byte[] edPublicKey)
    {
        if (signature.Length != 64 || edPublicKey.Length != 32) return false;
        try
        {
            return PublicKeyAuth.VerifyDetached(signature, message, edPublicKey);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Convert Ed25519 keys to X25519 for X3DH.</summary>
    public static byte[] EdToX25519Secret(byte[] edSecretKey)
    {
        if (edSecretKey is null || edSecretKey.Length != 64)
            throw new KestrelCryptoException("bad key length");
        try
        {
            return PublicKeyAuth.ConvertEd25519SecretKeyToCurve25519SecretKey(edSecretKey);
        }
        catch (Exception e)
        {
            throw new KestrelCryptoException("bad key", e);
        }
    }

    public static byte[] EdToX25519Public(byte[] edPublicKey)
    {
        if (edPublicKey is null || edPublicKey.Length != 32)
            throw new KestrelCryptoException("bad key length");
        try
        {
            return PublicKeyAuth.ConvertEd25519PublicKeyToCurve25519PublicKey(edPublicKey);
        }
        catch (Exception e)
        {
            throw new KestrelCryptoException("bad key", e);
        }
    }

    /// <summary>X25519 Diffie-Hellman. Fails on low-order points.</summary>
    public static byte[] Dh(byte[] secretKey, byte[] publicKey)
    {
        if (secretKey.Length != 32 || publicKey.Length != 32)
            throw new KestrelCryptoException("bad key length");
        try
        {
            var shared = ScalarMult.Mult(secretKey, publicKey);
            // libsodium returns -1 (and Sodium.Core throws) for an all-zero result.
            var allZero = true;
            foreach (var b in shared) if (b != 0) { allZero = false; break; }
            if (allZero) throw new KestrelCryptoException("bad public key");
            return shared;
        }
        catch (KestrelCryptoException)
        {
            throw;
        }
        catch (Exception e)
        {
            throw new KestrelCryptoException("bad public key", e);
        }
    }

    /// <summary>Encrypt with XChaCha20-Poly1305. Output: nonce(24) + ciphertext + tag.</summary>
    public static byte[] Seal(byte[] key, byte[] plaintext, byte[]? associatedData = null)
    {
        if (key.Length != KeyBytes) throw new KestrelCryptoException("bad key length");
        var nonce = SecretAeadXChaCha20Poly1305.GenerateNonce();
        var ct = SecretAeadXChaCha20Poly1305.Encrypt(plaintext, nonce, key, associatedData ?? Array.Empty<byte>());
        var outBytes = new byte[NonceBytes + ct.Length];
        Buffer.BlockCopy(nonce, 0, outBytes, 0, NonceBytes);
        Buffer.BlockCopy(ct, 0, outBytes, NonceBytes, ct.Length);
        return outBytes;
    }

    /// <summary>Decrypt a Seal() blob. Throws KestrelCryptoException when it is not authentic.</summary>
    public static byte[] Open(byte[] key, byte[] sealedBytes, byte[]? associatedData = null)
    {
        if (key.Length != KeyBytes) throw new KestrelCryptoException("bad key length");
        if (sealedBytes.Length < NonceBytes + MacBytes) throw new KestrelCryptoException("packet is too short");
        var nonce = new byte[NonceBytes];
        Buffer.BlockCopy(sealedBytes, 0, nonce, 0, NonceBytes);
        var ct = new byte[sealedBytes.Length - NonceBytes];
        Buffer.BlockCopy(sealedBytes, NonceBytes, ct, 0, ct.Length);
        try
        {
            return SecretAeadXChaCha20Poly1305.Decrypt(ct, nonce, key, associatedData ?? Array.Empty<byte>());
        }
        catch (Exception e)
        {
            throw new KestrelCryptoException("packet cannot be decrypted", e);
        }
    }
}
