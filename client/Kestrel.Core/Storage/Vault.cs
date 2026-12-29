using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Konscious.Security.Cryptography;
using Kestrel.Core.Crypto;

namespace Kestrel.Core.Storage;

/// <summary>Raw vault file on disk. All fields are base64.</summary>
public sealed class VaultFile
{
    public int Version { get; set; } = 1;
    public int MemoryKb { get; set; } = 65536;
    public int Iterations { get; set; } = 3;
    public int Parallelism { get; set; } = 1;
    public string Salt { get; set; } = "";
    /// <summary>Random vault key wrapped by Windows DPAPI for the current user.</summary>
    public string DpapiKey { get; set; } = "";
    /// <summary>Nonce + ciphertext + tag of the JSON store, base64.</summary>
    public string Cipher { get; set; } = "";
}

/// <summary>
/// Encrypted local vault. The data key is the Argon2id output of the
/// passphrase combined with a random key that Windows DPAPI wraps for the
/// current user. Both are needed to open the vault: the passphrase and the
/// same Windows user profile. The file is encrypted with XChaCha20-Poly1305.
/// </summary>
public sealed class Vault
{
    public string Path { get; }
    public VaultFile Header { get; private set; } = new();
    private byte[]? _dataKey;

    public Vault(string path)
    {
        Path = path;
    }

    public bool Exists => File.Exists(Path);

    /// <summary>Create a new vault, overwriting any old vault at the path.</summary>
    public void Create(string passphrase, byte[] dataKey, int memoryKb = 65536, int iterations = 3, int parallelism = 1)
    {
        if (string.IsNullOrEmpty(passphrase)) throw new ArgumentException("Passphrase is empty.");
        if (dataKey.Length != 32) throw new ArgumentException("Bad data key.");
        var saltBytes = Bytes.Random(32);
        var dpapiKey = Bytes.Random(32);
        var protectedKey = ProtectedData.Protect(dpapiKey, saltBytes, DataProtectionScope.CurrentUser);

        Header = new VaultFile
        {
            Version = 1,
            MemoryKb = memoryKb,
            Iterations = iterations,
            Parallelism = parallelism,
            Salt = Convert.ToBase64String(saltBytes),
            DpapiKey = Convert.ToBase64String(protectedKey),
            Cipher = "",
        };
        _dataKey = DeriveDataKey(passphrase, saltBytes, dpapiKey, Header);
    }

    private static byte[] DeriveDataKey(string passphrase, byte[] salt, byte[] dpapiKey, VaultFile header)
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

        if (header.Version != 1) throw new VaultException("Account file is from a newer version.");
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
                throw new VaultException("This account file can only be opened by the same Windows user.");
            }
        }
        catch (VaultException) { throw; }
        catch { throw new VaultException("Account file is damaged."); }

        var key = DeriveDataKey(passphrase, salt, dpapiKey, header);
        // Check the passphrase by decrypting the stored header cipher check.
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
        return Encoding.UTF8.GetBytes("KestrelVaultV1:" + header.Salt + ":" + header.DpapiKey);
    }

    public void ChangePassphrase(string oldPassphrase, string newPassphrase)
    {
        var plain = ReadStoreJson();
        Unlock(oldPassphrase);
        var dataKey = Bytes.Random(32);
        var old = Header;
        var saltBytes = Bytes.Random(32);
        var dpapiKey = Bytes.Random(32);
        var protectedKey = ProtectedData.Protect(dpapiKey, saltBytes, DataProtectionScope.CurrentUser);
        Header = new VaultFile
        {
            Version = 1,
            MemoryKb = old.MemoryKb,
            Iterations = old.Iterations,
            Parallelism = old.Parallelism,
            Salt = Convert.ToBase64String(saltBytes),
            DpapiKey = Convert.ToBase64String(protectedKey),
            Cipher = "",
        };
        _dataKey = DeriveDataKey(newPassphrase, saltBytes, dpapiKey, Header);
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
