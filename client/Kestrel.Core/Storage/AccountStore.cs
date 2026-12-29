using System.Text.Json;
using Kestrel.Core.Crypto;

namespace Kestrel.Core.Storage;

/// <summary>One Kestrel user: the folder named after the username.</summary>
public sealed class LocalAccount
{
    public string Name { get; init; } = "";
    public string FolderPath { get; init; } = "";

    public override string ToString() => Name;
}

/// <summary>A new Kestrel user with its unlocked vault and empty store.</summary>
public sealed class CreatedAccount
{
    public required LocalAccount Account { get; init; }
    public required Vault Vault { get; init; }
    public required StoreData Store { get; init; }
}

/// <summary>A Kestrel user after a successful login.</summary>
public sealed class OpenedAccount
{
    public required LocalAccount Account { get; init; }
    public required Vault Vault { get; init; }
    public required StoreData Store { get; init; }
}

/// <summary>
/// Kestrel users live directly in the base data folder, one subfolder per
/// username: &lt;base&gt;\&lt;username&gt;\kestrel.vault. There is no user list
/// on disk. Login takes the username and passphrase typed by the user.
/// </summary>
public static class AccountStore
{
    public const string VaultFileName = "kestrel.vault";
    public const string SettingsFileName = "settings.json";

    public static string AccountFolder(string baseDataDir, string userName)
    {
        userName = ValidateUserName(userName);
        return Path.Combine(baseDataDir, userName);
    }

    /// <summary>Check a typed username. Only letters, digits, space, dot, dash and underscore.</summary>
    public static string ValidateUserName(string? userName)
    {
        var name = (userName ?? "").Trim();
        if (name.Length == 0) throw new ArgumentException("Write a username.");
        if (name.Length > 40) throw new ArgumentException("The username can have at most 40 characters.");
        foreach (var ch in name)
        {
            if (!char.IsLetterOrDigit(ch) && ch != ' ' && ch != '.' && ch != '-' && ch != '_')
                throw new ArgumentException("Use only letters, numbers, spaces, dots, dashes and underscores in the username.");
        }
        if (name.StartsWith('.') || name.EndsWith('.'))
            throw new ArgumentException("The username cannot start or end with a dot.");
        var stem = name.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
            (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
             stem[3] >= '1' && stem[3] <= '9'))
            throw new ArgumentException("That username is reserved by Windows. Pick another name.");
        return name;
    }

    public static bool AccountExists(string baseDataDir, string userName)
    {
        try
        {
            var path = Path.Combine(AccountFolder(baseDataDir, userName), VaultFileName);
            return File.Exists(path);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Create a new Kestrel user in its own folder under the base folder.</summary>
    public static CreatedAccount CreateAccount(string baseDataDir, string userName, string passphrase,
        int memoryKb = 65536, int iterations = 3, int parallelism = 1)
    {
        var name = ValidateUserName(userName);
        if (string.IsNullOrEmpty(passphrase) || passphrase.Length < 8)
            throw new ArgumentException("The passphrase must be at least 8 characters.");

        var dir = Path.Combine(baseDataDir, name);
        var vaultPath = Path.Combine(dir, VaultFileName);
        if (File.Exists(vaultPath))
            throw new InvalidOperationException("This user already exists. Use Login.");

        // A single old vault at the base folder root (0.5.0 and older) has no
        // username in its path. If it opens with this passphrase and its name
        // is the typed name, the user already exists.
        var legacyPath = Path.Combine(baseDataDir, VaultFileName);
        if (File.Exists(legacyPath) && LegacyVaultMatches(legacyPath, name, passphrase))
            throw new InvalidOperationException("This user already exists. Use Login.");

        Directory.CreateDirectory(dir);
        var vault = new Vault(vaultPath);
        var account = AccountFactory.NewAccount(name);
        var store = new StoreData { Account = account };
        vault.Create(passphrase, Bytes.Random(32), memoryKb, iterations, parallelism);
        vault.SaveStoreJson(JsonSerializer.Serialize(store));

        return new CreatedAccount
        {
            Account = new LocalAccount { Name = name, FolderPath = dir },
            Vault = vault,
            Store = store,
        };
    }

    /// <summary>
    /// Login with the typed username and passphrase. The folder is
    /// &lt;base&gt;\&lt;username&gt;. An old vault at the base folder root is
    /// used once when the username and passphrase match, then it moves into
    /// the username folder and is upgraded to a portable vault.
    /// </summary>
    public static OpenedAccount Login(string baseDataDir, string userName, string passphrase)
    {
        var name = ValidateUserName(userName);
        if (string.IsNullOrEmpty(passphrase)) throw new VaultException("Write your passphrase.");

        var dir = Path.Combine(baseDataDir, name);
        var vaultPath = Path.Combine(dir, VaultFileName);
        if (File.Exists(vaultPath))
        {
            var vault = OpenAndUpgrade(vaultPath, passphrase);
            var store = ReadStore(vault);
            return new OpenedAccount
            {
                Account = new LocalAccount { Name = name, FolderPath = dir },
                Vault = vault,
                Store = store,
            };
        }

        var legacyPath = Path.Combine(baseDataDir, VaultFileName);
        if (File.Exists(legacyPath))
        {
            Vault? legacyVault = null;
            try
            {
                legacyVault = new Vault(legacyPath);
                legacyVault.Unlock(passphrase);
                var legacyStore = ReadStore(legacyVault);
                var storedName = (legacyStore.Account!.Name ?? "").Trim();
                if (!string.Equals(storedName, name, StringComparison.OrdinalIgnoreCase))
                    throw new VaultException("No user with this name exists on this computer. Check the username or click Create new user.");
                if (legacyVault.Header.Version < 2) legacyVault.UpgradeToPortable(passphrase);
                MoveLegacyFiles(baseDataDir, dir, legacyVault);
                return new OpenedAccount
                {
                    Account = new LocalAccount { Name = storedName.Length > 0 ? storedName : name, FolderPath = dir },
                    Vault = legacyVault,
                    Store = legacyStore,
                };
            }
            catch (VaultException)
            {
                throw;
            }
            catch (Exception)
            {
                throw new VaultException("Wrong passphrase.");
            }
        }

        throw new VaultException("No user with this name exists on this computer. Check the username or click Create new user.");
    }

    private static Vault OpenAndUpgrade(string vaultPath, string passphrase)
    {
        var vault = new Vault(vaultPath);
        vault.Unlock(passphrase);
        if (vault.Header.Version < 2) vault.UpgradeToPortable(passphrase);
        return vault;
    }

    private static StoreData ReadStore(Vault vault)
    {
        var json = vault.ReadStoreJson();
        var store = JsonSerializer.Deserialize<StoreData>(json) ?? new StoreData();
        if (store.Account is null) throw new VaultException("The account file has no account.");
        return store;
    }

    private static bool LegacyVaultMatches(string legacyPath, string name, string passphrase)
    {
        try
        {
            var vault = new Vault(legacyPath);
            vault.Unlock(passphrase);
            var store = ReadStore(vault);
            return string.Equals((store.Account!.Name ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void MoveLegacyFiles(string baseDataDir, string dir, Vault unlockedVault)
    {
        Directory.CreateDirectory(dir);
        unlockedVault.MoveTo(Path.Combine(dir, VaultFileName));
        var legacySettings = Path.Combine(baseDataDir, SettingsFileName);
        var newSettings = Path.Combine(dir, SettingsFileName);
        if (File.Exists(legacySettings) && !File.Exists(newSettings))
            File.Move(legacySettings, newSettings);
    }
}
