using System.Text.Json;
using Microsoft.Win32;

namespace Kestrel.Core.Storage;

/// <summary>Plain settings that are not secret: the server address and message sound option.</summary>
public sealed class AppSettings
{
    public string RelayUrl { get; set; } = "";

    /// <summary>True when Kestrel plays a sound for a new incoming message.</summary>
    public bool PlaySoundOnNewMessage { get; set; } = true;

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

/// <summary>
/// The "Start Kestrel when Windows starts" option for the signed-in Windows
/// user. Kestrel writes its program path to the current-user Run key. No
/// administrator rights are needed.
/// </summary>
public static class StartupRegistration
{
    internal const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string ApprovedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    internal const string ValueName = "Kestrel";

    /// <summary>Command line for the Windows Run key. Quotes keep spaces in the path.</summary>
    internal static string RunCommand(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !Path.IsPathFullyQualified(exePath))
            throw new ArgumentException("Kestrel needs the full path of its program file for startup.");
        return "\"" + Path.GetFullPath(exePath) + "\"";
    }

    /// <summary>True when the current Windows user starts this Kestrel at sign-in.</summary>
    public static bool IsEnabled() => IsEnabled(RunKeyPath, ApprovedKeyPath, Environment.ProcessPath);

    internal static bool IsEnabled(string runKeyPath, string? approvedKeyPath, string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(runKeyPath);
            if (key?.GetValue(ValueName) is not string value) return false;
            var expected = RunCommand(exePath);
            if (!string.Equals(value.Trim(), expected, StringComparison.OrdinalIgnoreCase)) return false;
            if (approvedKeyPath is not null && IsDisabledInStartupApps(approvedKeyPath)) return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Add or remove Kestrel in the startup list of the current Windows user.</summary>
    public static void SetEnabled(bool enabled, string? exePath) =>
        SetEnabled(enabled, exePath, RunKeyPath, ApprovedKeyPath);

    internal static void SetEnabled(bool enabled, string? exePath, string runKeyPath, string? approvedKeyPath)
    {
        var command = enabled ? RunCommand(exePath) : null;

        // Task Manager and Windows Settings keep a separate disabled flag.
        // Clear it before the Run value is written so that turning the option
        // on works again. A failure here stops the save.
        if (enabled && approvedKeyPath is not null)
        {
            using var approved = Registry.CurrentUser.OpenSubKey(approvedKeyPath, writable: true);
            approved?.DeleteValue(ValueName, throwOnMissingValue: false);
        }

        using var key = Registry.CurrentUser.CreateSubKey(runKeyPath, writable: true)
            ?? throw new InvalidOperationException("Kestrel could not open the Windows startup settings.");
        if (enabled)
        {
            key.SetValue(ValueName, command!, RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
            if (approvedKeyPath is not null)
            {
                try
                {
                    using var approved = Registry.CurrentUser.OpenSubKey(approvedKeyPath, writable: true);
                    approved?.DeleteValue(ValueName, throwOnMissingValue: false);
                }
                catch
                {
                    // The Run value is gone, so Kestrel will not start at sign-in.
                }
            }
        }
    }

    private static bool IsDisabledInStartupApps(string approvedKeyPath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(approvedKeyPath);
            return key?.GetValue(ValueName) is byte[] data && data.Length > 0 && (data[0] & 1) == 1;
        }
        catch
        {
            return false;
        }
    }
}
