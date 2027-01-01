using System.Security.AccessControl;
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
public sealed class Vault : IDisposable
{
    public string Path { get; private set; }
    public VaultFile Header { get; private set; } = new();
    private readonly string _lockPath;
    private FileStream? _sessionLock;
    private FileStream? _vaultHandle;
    private byte[]? _dataKey;

    public Vault(string path) : this(path, null) { }

    /// <summary>Open a vault and put its account lock in the given lock file.</summary>
    internal Vault(string path, string? lockPath)
    {
        Path = path;
        var dir = System.IO.Path.GetDirectoryName(path) ?? "";
        _lockPath = string.IsNullOrWhiteSpace(lockPath)
            ? System.IO.Path.Combine(dir, "kestrel.lock")
            : lockPath;
    }

    public bool Exists => File.Exists(Path);

    public void Dispose() => Lock();

    private string TempPath => Path + ".tmp";

    internal bool IsLockedFile(string path) =>
        string.Equals(path, Path, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(path, _lockPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Set the private ACL through the open vault and lock handles. A new
    /// FileInfo.SetAccessControl open is denied by the session handles.
    /// </summary>
    internal bool TrySetAccessControl(FileSecurity security)
    {
        lock (this)
        {
            var applied = false;
            if (_vaultHandle is not null)
            {
                try { _vaultHandle.SetAccessControl(security); applied = true; } catch { /* try the lock handle too */ }
            }
            if (_sessionLock is not null)
            {
                try { _sessionLock.SetAccessControl(security); applied = true; } catch { /* best effort */ }
            }
            return applied;
        }
    }

    /// <summary>
    /// Take the private lock file for this Kestrel user. Only one Kestrel
    /// window can hold it. The handle stays open until Lock, Dispose or the
    /// process exits. The vault file itself is kept open with FileShare.Read
    /// while the account is unlocked, so no other process can write, delete or
    /// rename it.
    /// </summary>
    internal void AcquireSessionLock()
    {
        lock (this)
        {
            if (_sessionLock is not null) return;
            var dir = System.IO.Path.GetDirectoryName(_lockPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            try
            {
                _sessionLock = new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, 1, FileOptions.None);
            }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                throw new VaultException("This user is open in another Kestrel window. Close the other window and try again.");
            }
            catch (UnauthorizedAccessException)
            {
                throw new VaultException("Kestrel cannot lock this user folder. Check the folder permissions and try again.");
            }
            catch (IOException)
            {
                throw new VaultException("Kestrel cannot use the lock file in this user folder. Check the folder and the disk.");
            }
        }
    }

    private FileStream OpenVaultHandle(FileMode mode)
    {
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        try
        {
            // Read and write through this handle. Other opens can read only;
            // write, delete and rename fail while the session is open.
            return new FileStream(Path, mode, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.None);
        }
        catch (IOException ex) when (IsSharingViolation(ex))
        {
            throw new VaultException("This user is open in another Kestrel window or program. Close it and try again.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new VaultException("Kestrel cannot open the account file. Check the folder permissions and try again.");
        }
        catch (FileNotFoundException)
        {
            throw new VaultException("No account on this computer.");
        }
        catch (IOException)
        {
            throw new VaultException("Kestrel cannot open the account file. Check the folder and the disk.");
        }
    }

    private static bool IsSharingViolation(IOException ex)
    {
        var code = ex.HResult & 0xFFFF;
        return code == 32 || code == 33; // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
    }

    private void ReleaseVaultHandle()
    {
        var handle = _vaultHandle;
        _vaultHandle = null;
        try { handle?.Dispose(); } catch { /* the file is unlocked when the handle closes */ }
    }

    private void ReleaseSessionLock()
    {
        var handle = _sessionLock;
        _sessionLock = null;
        try { handle?.Dispose(); } catch { /* the lock is released when the handle closes */ }
    }

    /// <summary>Move an unlocked vault file to a new path and keep using it there.</summary>
    public void MoveTo(string newPath)
    {
        lock (this)
        {
            if (_dataKey is null || _sessionLock is null) throw new VaultException("Account is locked.");
            if (string.Equals(Path, newPath, StringComparison.OrdinalIgnoreCase)) return;
            var dir = System.IO.Path.GetDirectoryName(newPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            // Windows cannot move a file that this process holds open without
            // delete sharing. The account lock file stays held during the move.
            ReleaseVaultHandle();
            try
            {
                File.Move(Path, newPath, overwrite: false);
            }
            catch
            {
                try { _vaultHandle = OpenVaultHandle(FileMode.Open); } catch { /* keep the original error */ }
                throw;
            }
            Path = newPath;
            _vaultHandle = OpenVaultHandle(FileMode.Open);
        }
    }

    /// <summary>Create a new version 2 vault at the path. Fails if another session holds this user.</summary>
    public void Create(string passphrase, byte[] dataKey, int memoryKb = 65536, int iterations = 3, int parallelism = 1)
    {
        if (string.IsNullOrEmpty(passphrase)) throw new ArgumentException("Passphrase is empty.");
        if (dataKey.Length != 32) throw new ArgumentException("Bad data key.");
        lock (this)
        {
            bool acquiredHere = _sessionLock is null;
            AcquireSessionLock();
            try
            {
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
            catch
            {
                if (acquiredHere)
                {
                    ReleaseVaultHandle();
                    ReleaseSessionLock();
                }
                throw;
            }
        }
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
        UnlockCore(passphrase, takeSessionLock: true);
    }

    /// <summary>
    /// Check an old root vault before it moves into a user folder. This takes
    /// no session lock and makes no files. It must not save changes.
    /// </summary>
    internal void UnlockForCheck(string passphrase)
    {
        UnlockCore(passphrase, takeSessionLock: false);
    }

    private void UnlockCore(string passphrase, bool takeSessionLock)
    {
        lock (this)
        {
            if (!Exists) throw new VaultException("No account on this computer.");
            bool acquiredLockHere = false;
            bool openedVaultHere = false;
            try
            {
                if (takeSessionLock)
                {
                    if (_sessionLock is null)
                    {
                        AcquireSessionLock();
                        acquiredLockHere = true;
                    }
                    if (_vaultHandle is null)
                    {
                        _vaultHandle = OpenVaultHandle(FileMode.Open);
                        openedVaultHere = true;
                    }
                }

                string text = takeSessionLock ? ReadVaultText(_vaultHandle!) : File.ReadAllText(Path);
                VaultFile header;
                byte[] key;
                try
                {
                    (header, key) = DecodeAndVerify(text, passphrase);
                }
                catch (VaultException) when (takeSessionLock)
                {
                    if (!TryRecoverTemp(passphrase, out var recoveredHeader, out var recoveredKey, out var recoveredText))
                        throw;
                    // The main file was cut off during a save. Write the complete
                    // temp copy back through the locked handle.
                    _vaultHandle!.Position = 0;
                    _vaultHandle.SetLength(0);
                    var bytes = Encoding.UTF8.GetBytes(recoveredText!);
                    _vaultHandle.Write(bytes, 0, bytes.Length);
                    _vaultHandle.Flush(flushToDisk: true);
                    TryDeleteFile(TempPath);
                    header = recoveredHeader!;
                    key = recoveredKey!;
                }

                _dataKey = key;
                Header = header;
                if (takeSessionLock) TryDeleteFile(TempPath);
            }
            catch
            {
                if (openedVaultHere) ReleaseVaultHandle();
                if (acquiredLockHere) ReleaseSessionLock();
                throw;
            }
        }
    }

    private static string ReadVaultText(FileStream handle)
    {
        handle.Position = 0;
        using var reader = new StreamReader(handle, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
            bufferSize: 4096, leaveOpen: true);
        return reader.ReadToEnd();
    }

    private bool TryRecoverTemp(string passphrase, out VaultFile? header, out byte[]? key, out string? text)
    {
        header = null;
        key = null;
        text = null;
        try
        {
            if (!File.Exists(TempPath)) return false;
            var tmp = File.ReadAllText(TempPath);
            (header, key) = DecodeAndVerify(tmp, passphrase);
            text = tmp;
            return true;
        }
        catch
        {
            header = null;
            key = null;
            text = null;
            return false;
        }
    }

    private static (VaultFile Header, byte[] Key) DecodeAndVerify(string text, string passphrase)
    {
        VaultFile header;
        try
        {
            header = JsonSerializer.Deserialize<VaultFile>(text) ?? throw new VaultException("Account file is damaged.");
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
        if (!string.IsNullOrEmpty(header.Cipher))
        {
            try
            {
                var blob = Convert.FromBase64String(header.Cipher);
                _ = SodiumBox.Open(key, blob, AadFor(header));
            }
            catch
            {
                throw new VaultException("Wrong passphrase.");
            }
        }
        return (header, key);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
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

    /// <summary>
    /// Check a passphrase against the open vault without changes. Returns
    /// false for a wrong passphrase. Throws if the account is locked.
    /// </summary>
    public bool CheckPassphrase(string passphrase)
    {
        if (string.IsNullOrEmpty(passphrase)) return false;
        lock (this)
        {
            if (_dataKey is null) throw new VaultException("Account is locked.");
            if (string.IsNullOrEmpty(Header.Cipher)) return false;
            try
            {
                var (_, key) = DecodeAndVerify(JsonSerializer.Serialize(Header), passphrase);
                CryptographicOperations.ZeroMemory(key);
                return true;
            }
            catch (VaultException)
            {
                return false;
            }
        }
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
        lock (this)
        {
            if (_dataKey is null) throw new VaultException("Account is locked.");
            if (_sessionLock is null) throw new VaultException("Open the account before saving.");
            var blob = SodiumBox.Seal(_dataKey, Encoding.UTF8.GetBytes(json), AadFor(Header));
            Header.Cipher = Convert.ToBase64String(blob);
            var dir = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Header));
            var tmp = TempPath;

            // Write a complete copy first, then copy it into the vault file that
            // this session keeps open. If Kestrel stops during the copy, the
            // next unlock reads the complete temp copy back.
            using (var tmpStream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough))
            {
                tmpStream.Write(bytes, 0, bytes.Length);
                tmpStream.Flush(flushToDisk: true);
            }
            if (_vaultHandle is null) _vaultHandle = OpenVaultHandle(FileMode.Create);
            _vaultHandle.Position = 0;
            _vaultHandle.SetLength(0);
            _vaultHandle.Write(bytes, 0, bytes.Length);
            _vaultHandle.Flush(flushToDisk: true);
            TryDeleteFile(tmp);
        }
    }

    public void Lock()
    {
        lock (this)
        {
            _dataKey = null;
            ReleaseVaultHandle();
            ReleaseSessionLock();
        }
    }
}

public sealed class VaultException : Exception
{
    public VaultException(string message) : base(message) { }
}
