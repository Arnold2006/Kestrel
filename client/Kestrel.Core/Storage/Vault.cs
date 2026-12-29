using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Konscious.Security.Cryptography;
using Kestrel.Core.Crypto;

namespace Kestrel.Core.Storage;

/// <summary>Raw vault file on disk. All fields are base64.</summary>
public sealed class VaultFile
{
    public int Version { get; set; } = 2;
    public int MemoryKb { get; set; } = 65536;
    public int Iterations { get; set; } = 3;
    public int Parallelism { get; set; } = 1;
    public string Salt { get; set; } = "";
    /// <summary>Only used by old version 1 vaults: random key wrapped by Windows DPAPI.</summary>
    public string DpapiKey { get; set; } = "";
    /// <summary>Nonce + ciphertext + tag of the JSON store, base64.</summary>
    public string Cipher { get; set; } = "";
}

/// <summary>
/// Encrypted local vault. The data key comes from the Argon2id output of the
/// passphrase and a random salt, through HKDF-SHA256. The file is encrypted
/// with XChaCha20-Poly1305. Version 2 is not tied to a Windows user. Old
/// version 1 vaults also used a Windows DPAPI key; they still open for that
/// user and are upgraded to version 2 after a successful unlock.
/// </summary>
public sealed class Vault
{
    public string Path { get; private set; }
    public VaultFile Header { get; private set; } = new();
    private byte[]? _dataKey;

    public Vault(string path)
    {
        Path = path;
    }

    public bool Exists => File.Exists(Path);

    /// <summary>Move an unlocked vault file to a new path and keep using it there.</summary>
    public void MoveTo(string newPath)
    {
        if (_dataKey is null) throw new VaultException("Account is locked.");
        if (string.Equals(Path, newPath, StringComparison.OrdinalIgnoreCase)) return;
        var dir = System.IO.Path.GetDirectoryName(newPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.Move(Path, newPath, overwrite: false);
        Path = newPath;
    }

    /// <summary>Create a new version 2 vault, overwriting any old vault at the path.</summary>
    public void Create(string passphrase, byte[] dataKey, int memoryKb = 65536, int iterations = 3, int parallelism = 1)
    {
        if (string.IsNullOrEmpty(passphrase)) throw new ArgumentException("Passphrase is empty.");
        if (dataKey.Length != 32) throw new ArgumentException("Bad data key.");
        var saltBytes = Bytes.Random(32);

        Header = new VaultFile
        {
            Version = 2,
            MemoryKb = memoryKb,
            Iterations = iterations,
            Parallelism = parallelism,
            Salt = Convert.ToBase64String(saltBytes),
            DpapiKey = "",
            Cipher = "",
        };
        _dataKey = DerivePassphraseKey(passphrase, saltBytes, Header, "KestrelVaultV2");
    }

    private static byte[] DerivePassphraseKey(string passphrase, byte[] salt, VaultFile header, string info)
    {
        var argon = new Argon2id(Encoding.UTF8.GetBytes(passphrase))
        {
            Salt = salt,
            MemorySize = header.MemoryKb,
            Iterations = header.Iterations,
            DegreeOfParallelism = header.Parallelism,
        };
        var passKey = argon.GetBytes(32);
        return Bytes.Hkdf(passKey, salt, info, 32);
    }

    private static byte[] DeriveLegacyDataKey(string passphrase, byte[] salt, byte[] dpapiKey, VaultFile header)
    {
        var argon = new Argon2id(Encoding.UTF8.GetBytes(passphrase))
        {
            Salt = salt,
            MemorySize = header.MemoryKb,
            Iterations = header.Iterations,
            DegreeOfParallelism = header.Parallelism,
        };
        var passKey = argon.GetBytes(32);
        var combined = new byte[64];
        Buffer.BlockCopy(passKey, 0, combined, 0, 32);
        Buffer.BlockCopy(dpapiKey, 0, combined, 32, 32);
        return Bytes.Hkdf(combined, salt, "KestrelVaultV1", 32);
    }

    /// <summary>Unlock with the passphrase. Throws VaultException on failure.</summary>
    public void Unlock(string passphrase)
    {
        if (!Exists) throw new VaultException("No account on this computer.");
        VaultFile header;
        try
        {
            header = JsonSerializer.Deserialize<VaultFile>(File.ReadAllText(Path)) ?? throw new VaultException("Account file is damaged.");
        }
        catch (VaultException) { throw; }
        catch { throw new VaultException("Account file is damaged."); }

        if (header.Version != 1 && header.Version != 2)
            throw new VaultException("Account file is from a newer version.");

        byte[] key;
        if (header.Version == 1)
        {
            byte[] salt, dpapiKey;
            try
            {
                salt = Convert.FromBase64String(header.Salt);
                var protectedKey = Convert.FromBase64String(header.DpapiKey);
                try
                {
                    dpapiKey = ProtectedData.Unprotect(protectedKey, salt, DataProtectionScope.CurrentUser);
                }
                catch
                {
                    throw new VaultException("This old account file can only be opened by the Windows user that made it.");
                }
            }
            catch (VaultException) { throw; }
            catch { throw new VaultException("Account file is damaged."); }
            key = DeriveLegacyDataKey(passphrase, salt, dpapiKey, header);
        }
        else
        {
            byte[] salt;
            try { salt = Convert.FromBase64String(header.Salt); }
            catch { throw new VaultException("Account file is damaged."); }
            key = DerivePassphraseKey(passphrase, salt, header, "KestrelVaultV2");
        }

        // Check the passphrase by decrypting the stored cipher.
        if (string.IsNullOrEmpty(header.Cipher))
        {
            _dataKey = key;
            Header = header;
            return;
        }
        try
        {
            var blob = Convert.FromBase64String(header.Cipher);
            _ = SodiumBox.Open(key, blob, AadFor(header));
        }
        catch
        {
            throw new VaultException("Wrong passphrase.");
        }
        _dataKey = key;
        Header = header;
    }

    private static byte[] AadFor(VaultFile header)
    {
        if (header.Version >= 2)
            return Encoding.UTF8.GetBytes("KestrelVaultV2:" + header.Salt + ":");
        return Encoding.UTF8.GetBytes("KestrelVaultV1:" + header.Salt + ":" + header.DpapiKey);
    }

    /// <summary>Turn an unlocked old version 1 vault into a portable version 2 vault.</summary>
    public void UpgradeToPortable(string passphrase)
    {
        if (_dataKey is null) throw new VaultException("Account is locked.");
        if (Header.Version >= 2) return;
        var plain = ReadStoreJson();
        var old = Header;
        var saltBytes = Bytes.Random(32);
        Header = new VaultFile
        {
            Version = 2,
            MemoryKb = old.MemoryKb,
            Iterations = old.Iterations,
            Parallelism = old.Parallelism,
            Salt = Convert.ToBase64String(saltBytes),
            DpapiKey = "",
            Cipher = "",
        };
        _dataKey = DerivePassphraseKey(passphrase, saltBytes, Header, "KestrelVaultV2");
        SaveStoreJson(plain);
    }

    public void ChangePassphrase(string oldPassphrase, string newPassphrase)
    {
        var plain = ReadStoreJson();
        Unlock(oldPassphrase);
        var old = Header;
        var saltBytes = Bytes.Random(32);
        Header = new VaultFile
        {
            Version = 2,
            MemoryKb = old.MemoryKb,
            Iterations = old.Iterations,
            Parallelism = old.Parallelism,
            Salt = Convert.ToBase64String(saltBytes),
            DpapiKey = "",
            Cipher = "",
        };
        _dataKey = DerivePassphraseKey(newPassphrase, saltBytes, Header, "KestrelVaultV2");
        SaveStoreJson(plain);
    }

    public string ReadStoreJson()
    {
        if (_dataKey is null) throw new VaultException("Account is locked.");
        if (string.IsNullOrEmpty(Header.Cipher)) return "{}";
        var blob = Convert.FromBase64String(Header.Cipher);
        var plain = SodiumBox.Open(_dataKey, blob, AadFor(Header));
        return Encoding.UTF8.GetString(plain);
    }

    public void SaveStoreJson(string json)
    {
        if (_dataKey is null) throw new VaultException("Account is locked.");
        var blob = SodiumBox.Seal(_dataKey, Encoding.UTF8.GetBytes(json), AadFor(Header));
        Header.Cipher = Convert.ToBase64String(blob);
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Header));
        File.Move(tmp, Path, overwrite: true);
    }

    public void Lock()
    {
        _dataKey = null;
    }
}

public sealed class VaultException : Exception
{
    public VaultException(string message) : base(message) { }
}
