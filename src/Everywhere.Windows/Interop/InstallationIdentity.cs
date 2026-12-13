using System.Text.Json;
using Everywhere.Interop;
using Microsoft.Win32;

namespace Everywhere.Windows.Interop;

/// <summary>
/// Captures the resolved Windows installation layout and normalized distribution channel for an executable path.
/// </summary>
public readonly record struct WindowsInstallationInfo(bool IsInstalled, string DistributionChannel);

public static class InstallationIdentity
{
    // The existing Inno AppId includes the second closing brace; changing this key would break installed-update detection.
    private const string RegistryInstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{D66EA41B-8DEB-4E5A-9D32-AB4F8305F664}}_is1";

    public static WindowsInstallationInfo Resolve(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return new WindowsInstallationInfo(false, DistributionChannels.Portable);
        }

        using var machineKey = Registry.LocalMachine.OpenSubKey(RegistryInstallKey);
        if (IsCurrentInstallation(machineKey, executablePath))
        {
            return new WindowsInstallationInfo(true, NormalizeDistributionChannel(machineKey?.GetValue("Distribution")?.ToString()));
        }

        using var legacyUserKey = Registry.CurrentUser.OpenSubKey(RegistryInstallKey);
        if (IsCurrentInstallation(legacyUserKey, executablePath))
        {
            return new WindowsInstallationInfo(true, NormalizeDistributionChannel(legacyUserKey?.GetValue("Distribution")?.ToString()));
        }

        return IsScoopInstallation(executablePath) ?
            new WindowsInstallationInfo(false, DistributionChannels.Scoop) :
            new WindowsInstallationInfo(false, DistributionChannels.Portable);
    }

    public static bool IsCurrentRegisteredInstallation(string executablePath) => Resolve(executablePath).IsInstalled;

    public static string GetDistributionChannel(string executablePath) => Resolve(executablePath).DistributionChannel;

    public static bool IsScoopInstallation(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return false;
        }

        string? processDirectory;
        try
        {
            processDirectory = Path.GetDirectoryName(Path.GetFullPath(executablePath));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(processDirectory) || !Directory.Exists(processDirectory))
        {
            return false;
        }

        // Modern Scoop writes scoop-install.json / scoop-manifest.json; classic Scoop writes install.json / manifest.json.
        var hasManifest =
            File.Exists(Path.Combine(processDirectory, "scoop-manifest.json")) ||
            File.Exists(Path.Combine(processDirectory, "manifest.json"));
        if (!hasManifest)
        {
            return false;
        }

        var installInfoPath = ResolveExistingFile(
            Path.Combine(processDirectory, "scoop-install.json"),
            Path.Combine(processDirectory, "install.json"));
        if (installInfoPath is null)
        {
            return false;
        }

        try
        {
            using var stream = File.OpenRead(installInfoPath);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            return HasNonEmptyStringProperty(document.RootElement, "architecture") &&
                (HasNonEmptyStringProperty(document.RootElement, "bucket") ||
                 HasNonEmptyStringProperty(document.RootElement, "url"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static string? ResolveExistingFile(string primaryPath, string fallbackPath)
    {
        if (File.Exists(primaryPath)) return primaryPath;
        return File.Exists(fallbackPath) ? fallbackPath : null;
    }

    private static bool HasNonEmptyStringProperty(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString());

    public static string NormalizeDistributionChannel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return DistributionChannels.Direct;

        var normalized = value.Trim().ToLowerInvariant();
        if (normalized.Length is 0 or > 32) return DistributionChannels.Direct;

        foreach (var ch in normalized)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
            {
                return DistributionChannels.Direct;
            }
        }

        return normalized;
    }

    private static bool IsCurrentInstallation(RegistryKey? key, string executablePath)
    {
        var installLocation = key?.GetValue("InstallLocation")?.ToString();
        var processDirectory = Path.GetDirectoryName(executablePath);
        if (string.IsNullOrWhiteSpace(installLocation) || string.IsNullOrWhiteSpace(processDirectory))
        {
            return false;
        }

        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(installLocation)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(processDirectory)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}