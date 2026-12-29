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
    /// Read the folder for encrypted data. Order: pointer file in baseDir
    /// (picked inside the app), then installerDir (picked in the installer),
    /// then baseDir. Missing or bad values fall back to the next choice.
    /// </summary>
    public static string LoadDataDir(string baseDir, string? installerDir = null)
    {
        try
        {
            var path = PointerPath(baseDir);
            if (File.Exists(path))
            {
                var dir = File.ReadAllText(path).Trim();
                if (Path.IsPathFullyQualified(dir)) return dir;
            }
        }
        catch
        {
            // A damaged pointer falls back to the next choice.
        }
        if (!string.IsNullOrEmpty(installerDir) && Path.IsPathFullyQualified(installerDir))
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(installerDir));
        return baseDir;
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
