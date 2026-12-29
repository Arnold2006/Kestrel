using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Kestrel.Core.Storage;

/// <summary>Plain settings that are not secret: the server address.</summary>
public sealed class AppSettings
{
    public string RelayUrl { get; set; } = "";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Default folder for the vault and settings.</summary>
    public static string DefaultDataDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kestrel");

    private static string PointerPath(string baseDir) => Path.Combine(baseDir, "datadir.txt");

    /// <summary>
    /// Read the data folder chosen in the Kestrel installer
    /// (HKLM\Software\Kestrel\DataDir). Returns null when it is missing or bad.
    /// This folder is a base folder for all Windows users.
    /// </summary>
    public static string? ReadInstallerDataDir()
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(@"Software\Kestrel");
            var dir = (key?.GetValue("DataDir") as string)?.Trim();
            if (!string.IsNullOrEmpty(dir) && Path.IsPathFullyQualified(dir))
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        }
        catch
        {
            // No installer value: use the default folder.
        }
        return null;
    }

    /// <summary>
    /// Folder name for one Windows user: the user name plus 8 hex characters
    /// from the SHA-256 of the user SID. The SID suffix keeps two users with
    /// the same name (for example a local and a domain account) apart.
    /// </summary>
    public static string UserFolderName(string userName, string sid)
    {
        var sb = new StringBuilder();
        foreach (var ch in (userName ?? "").Trim())
            sb.Append(char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == '.' ? ch : '_');
        var safe = sb.ToString().Trim('.', ' ');
        if (safe.Length == 0) safe = "user";
        if (safe.Length > 32) safe = safe[..32];
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sid ?? ""));
        var suffix = Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
        return $"{safe}-{suffix}";
    }

    /// <summary>Folder name for the Windows user that runs this process.</summary>
    public static string CurrentUserFolderName()
    {
        var sid = "";
        try { sid = WindowsIdentity.GetCurrent().User?.Value ?? ""; }
        catch { /* no Windows identity: use the empty SID */ }
        return UserFolderName(Environment.UserName, sid);
    }

    /// <summary>
    /// Read the folder for encrypted data. Order: pointer file in baseDir
    /// (picked inside the app), then the installer base folder with a private
    /// subfolder for this Windows user, then baseDir. Missing or bad values
    /// fall back to the next choice.
    /// </summary>
    public static string LoadDataDir(string baseDir, string? installerDir = null)
        => LoadDataDir(baseDir, installerDir, CurrentUserFolderName());

    public static string LoadDataDir(string baseDir, string? installerDir, string userFolderName)
    {
        string? pointerDir = null;
        try
        {
            var path = PointerPath(baseDir);
            if (File.Exists(path))
            {
                var dir = File.ReadAllText(path).Trim();
                if (Path.IsPathFullyQualified(dir))
                    pointerDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            }
        }
        catch
        {
            // A damaged pointer falls back to the next choice.
        }

        var installerBase = !string.IsNullOrEmpty(installerDir) && Path.IsPathFullyQualified(installerDir)
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(installerDir))
            : null;

        // A pointer to the installer base folder is left over from version
        // 0.3.0, when all users shared that folder. Use the private folder now.
        if (pointerDir is not null && (installerBase is null || !PathEquals(pointerDir, installerBase)))
            return pointerDir;

        if (installerBase is not null)
        {
            var userDir = Path.Combine(installerBase, userFolderName);
            TryMigrateLegacyVault(installerBase, userDir);
            return userDir;
        }

        return baseDir;
    }

    private static bool PathEquals(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Move a vault made by version 0.3.0 (directly in the installer folder)
    /// into this user's private folder, but only when Windows DPAPI shows that
    /// the vault belongs to the current Windows user.
    /// </summary>
    private static void TryMigrateLegacyVault(string legacyDir, string userDir)
    {
        try
        {
            var legacyVault = Path.Combine(legacyDir, "kestrel.vault");
            var userVault = Path.Combine(userDir, "kestrel.vault");
            if (File.Exists(userVault) || !File.Exists(legacyVault)) return;
            if (!VaultBelongsToCurrentUser(legacyVault)) return;
            Directory.CreateDirectory(userDir);
            File.Move(legacyVault, userVault);
            var legacySettings = Path.Combine(legacyDir, "settings.json");
            if (File.Exists(legacySettings))
                File.Move(legacySettings, Path.Combine(userDir, "settings.json"));
        }
        catch
        {
            // The private folder still works even if the old file cannot move.
        }
    }

    private static bool VaultBelongsToCurrentUser(string vaultPath)
    {
        try
        {
            var header = JsonSerializer.Deserialize<VaultFile>(File.ReadAllText(vaultPath));
            if (header is null) return false;
            var salt = Convert.FromBase64String(header.Salt);
            var protectedKey = Convert.FromBase64String(header.DpapiKey);
            _ = ProtectedData.Unprotect(protectedKey, salt, DataProtectionScope.CurrentUser);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Save the folder the user picked for encrypted data.</summary>
    public static void SaveDataDir(string baseDir, string dataDir)
    {
        Directory.CreateDirectory(baseDir);
        File.WriteAllText(PointerPath(baseDir), dataDir);
    }

    public static AppSettings Load(string dataDir)
    {
        var path = Path.Combine(dataDir, "settings.json");
        try
        {
            if (File.Exists(path))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOpts);
                if (s is not null) return s;
            }
        }
        catch
        {
            // A damaged settings file falls back to defaults.
        }
        return new AppSettings();
    }

    public void Save(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, "settings.json");
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOpts));
    }
}
