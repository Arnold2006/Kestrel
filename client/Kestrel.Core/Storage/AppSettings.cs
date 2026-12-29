using System.Text.Json;
using Microsoft.Win32;

namespace Kestrel.Core.Storage;

/// <summary>Plain settings that are not secret: the server address.</summary>
public sealed class AppSettings
{
    public string RelayUrl { get; set; } = "";

    /// <summary>True when a server address is set. False when it is empty or only spaces.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasRelayUrl => !string.IsNullOrWhiteSpace(RelayUrl);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Fallback base folder when the installer value is missing.</summary>
    public static string DefaultBaseDataDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kestrel");

    /// <summary>
    /// Read the base data folder chosen in the Kestrel installer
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
            // No installer value: use the fallback folder.
        }
        return null;
    }

    /// <summary>
    /// Base folder for all Kestrel users on this computer. The installer
    /// sets it; without an installer value the fallback folder is used.
    /// </summary>
    public static string BaseDataDir(string? installerDir)
    {
        if (!string.IsNullOrEmpty(installerDir) && Path.IsPathFullyQualified(installerDir))
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(installerDir));
        return DefaultBaseDataDir();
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
