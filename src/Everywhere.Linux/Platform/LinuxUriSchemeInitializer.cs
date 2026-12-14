using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Everywhere.Common;
using Everywhere.Extensions;
using Everywhere.Messages;
using Serilog;
using Tmds.DBus.Protocol;

namespace Everywhere.Linux.Platform;

/// <summary>
/// Registers the <c>sylinko-everywhere://</c> desktop URI scheme handler during startup.
/// </summary>
public sealed class LinuxUriSchemeInitializer : IAsyncInitializer
{
    private const string PortalService = "org.freedesktop.portal.Desktop";
    private static readonly string[] DesktopDirectoryVariables = ["XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME"];

    /// <inheritdoc />
    public static AsyncInitializerIndex Index => AsyncInitializerIndex.Startup;

    /// <inheritdoc />
    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested)
        {
            RegisterAsync(cancellationToken).Detach(Log.ForContext<LinuxUriSchemeInitializer>().ToExceptionHandler());
        }

        return Task.CompletedTask;
    }

    private static async Task RegisterAsync(CancellationToken cancellationToken)
    {
        try
        {
            var desktop = await ReadDesktopEnvironmentAsync(cancellationToken).ConfigureAwait(false);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var data = desktop.GetValueOrDefault("XDG_DATA_HOME");
            var applications = Path.Combine(
                data is not null && Path.IsPathFullyQualified(data) ? data : Path.Combine(home, ".local", "share"),
                "applications");
            Directory.CreateDirectory(applications);

            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The callback executable is unavailable.");
            var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(executable)))[..16];
            var fileName = "com.sylinko.Everywhere.UrlHandler." + identity + ".desktop";
            var arguments = new List<string> { "/usr/bin/env" };

            // Only Everywhere receives its application profile. xdg-mime below
            // runs in the desktop broker's environment, as the browser does.
            foreach (var key in DesktopDirectoryVariables.Concat(new[]
            {
                "HYPRLAND_INSTANCE_SIGNATURE",
                "XDG_RUNTIME_DIR",
                "WAYLAND_DISPLAY",
                "DISPLAY",
                "DBUS_SESSION_BUS_ADDRESS"
            }))
            {
                if (Environment.GetEnvironmentVariable(key) is { Length: > 0 } value)
                {
                    arguments.Add(key + "=" + value);
                }
            }

            arguments.Add(executable);
            var command = string.Join(" ", arguments.Select(QuoteDesktopArgument)) + " %u";
            var scheme = UrlProtocolCallbackMessage.Scheme;
            var entry =
                $"[Desktop Entry]\nType=Application\nName=Everywhere URL callback\nNoDisplay=true\nTerminal=false\nExec={command}\nMimeType=x-scheme-handler/{scheme};\n";
            var path = Path.Combine(applications, fileName);
            var temporary = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllTextAsync(temporary, entry, cancellationToken).ConfigureAwait(false);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }

            if (!await RunDesktopToolAsync("update-desktop-database", [applications], environmentOverrides: null, cancellationToken)
                    .ConfigureAwait(false))
            {
                Log.ForContext<LinuxUriSchemeInitializer>().Warning("Desktop database refresh returned a non-zero exit status.");
                return;
            }

            var xdgMime = await RunDesktopToolAsync(
                    "xdg-mime",
                    ["default", fileName, "x-scheme-handler/" + scheme],
                    desktop,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!xdgMime && !cancellationToken.IsCancellationRequested)
            {
                Log.ForContext<LinuxUriSchemeInitializer>().Warning(
                    "Failed to register default URI scheme handler for '{Scheme}'.",
                    scheme);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            Log.Warning("The application callback registration failed ({FailureType}).", exception.GetType().Name);
        }
    }

    private static async Task<bool> RunDesktopToolAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?>? environmentOverrides,
        CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(fileName) { UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        if (environmentOverrides is not null)
        {
            foreach (var key in DesktopDirectoryVariables)
            {
                if (environmentOverrides.TryGetValue(key, out var value) && value is not null)
                {
                    start.Environment[key] = value;
                }
                else
                {
                    start.Environment.Remove(key);
                }
            }
        }

        using var process = Process.Start(start);
        if (process is null)
        {
            return false;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill();
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return false;
        }
    }

    private static async Task<Dictionary<string, string?>> ReadDesktopEnvironmentAsync(CancellationToken cancellationToken)
    {
        var result = DesktopDirectoryVariables.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        if (DBusAddress.Session is not { } address)
        {
            return result;
        }

        try
        {
            // Resolve the actual OpenURI broker, not an arbitrary desktop process.
            // Only its XDG directory variables are retained; no environment values
            // or URI callback contents are logged.
            using var connection = new DBusConnection(address);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            await connection.ConnectAsync().AsTask().WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            var pid = await connection.CallMethodAsync(
                    CreateBrokerPidRequest(connection),
                    static (message, _) => message.GetBodyReader().ReadUInt32())
                .WaitAsync(timeoutCts.Token)
                .ConfigureAwait(false);
            var environment = await File.ReadAllTextAsync($"/proc/{pid}/environ", cancellationToken).ConfigureAwait(false);
            foreach (var key in DesktopDirectoryVariables)
            {
                result[key] = environment.Split('\0')
                    .FirstOrDefault(item => item.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..];
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or DBusErrorReplyException or TimeoutException or OperationCanceledException)
        {
            Log.Debug("Desktop callback registration will use the current session directories ({FailureType}).", exception.GetType().Name);
        }

        return result;
    }

    private static MessageBuffer CreateBrokerPidRequest(DBusConnection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: "org.freedesktop.DBus",
            path: "/org/freedesktop/DBus",
            @interface: "org.freedesktop.DBus",
            member: "GetConnectionUnixProcessID",
            signature: "s");
        writer.WriteString(PortalService);
        return writer.CreateMessage();
    }

    private static string QuoteDesktopArgument(string value)
    {
        // xdg-open's generic backend does not unquote simple Exec tokens. Leave
        // safe tokens bare so Hyprland can resolve the executable and env assignments.
        var escaped = value.Replace("%", "%%");
        if (!value.Any(character => char.IsWhiteSpace(character) || "\"'\\><~|&;$*?#()`".Contains(character)))
        {
            return escaped;
        }

        escaped = escaped.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("`", "\\`").Replace("$", "\\$");
        // Desktop string escaping is applied before Exec argument unquoting.
        return "\"" + escaped.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "\"";
    }
}
