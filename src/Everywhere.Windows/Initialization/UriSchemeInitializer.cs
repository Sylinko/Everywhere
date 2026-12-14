using Everywhere.Common;
using Everywhere.Messages;
using Microsoft.Win32;
using Serilog;

namespace Everywhere.Windows.Initialization;

/// <summary>
/// Registers the <c>sylinko-everywhere://</c> protocol handler in the current user's Windows Registry during startup.
/// </summary>
public sealed class UriSchemeInitializer : IAsyncInitializer
{
    /// <inheritdoc />
    public static AsyncInitializerIndex Index => AsyncInitializerIndex.Startup;

    /// <inheritdoc />
    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
            {
                return Task.CompletedTask;
            }

            const string CommandKeyPath = $@"Software\Classes\{UrlProtocolCallbackMessage.Scheme}";
            const string CommandSubPath = @"shell\open\command";
            var command = $"\"{exePath}\" \"%1\"";

            using (var existingKey = Registry.CurrentUser.OpenSubKey($@"{CommandKeyPath}\{CommandSubPath}", writable: false))
            {
                if (existingKey?.GetValue(null) is string existingValue && existingValue == command)
                {
                    return Task.CompletedTask;
                }
            }

            using var registry = Registry.CurrentUser.CreateSubKey(CommandKeyPath);
            if (registry is null)
            {
                return Task.CompletedTask;
            }

            registry.SetValue(null, "URL: Sylinko Everywhere Protocol");
            registry.SetValue("URL Protocol", string.Empty);

            using var commandKey = registry.CreateSubKey(CommandSubPath);
            commandKey?.SetValue(null, command);
        }
        catch (Exception ex)
        {
            Log.ForContext<UriSchemeInitializer>().Error(ex, "Failed to register URL protocol");
        }

        return Task.CompletedTask;
    }
}
