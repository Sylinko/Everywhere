using System.Globalization;
using Everywhere.Interop;
using Everywhere.Linux.Desktop;
using Serilog;
using Tmds.DBus.Protocol;

namespace Everywhere.Linux.Platform;

/// <summary>
/// Reads and observes reduced-motion preferences on Linux via the XDG Desktop Portal Settings interface,
/// falling back to <c>GTK_ENABLE_ANIMATIONS</c> and local KDE/GTK configuration files when no portal is available.
/// </summary>
internal sealed class LinuxSystemMotionSettings(LinuxDesktopServices desktopServices) : ISystemMotionSettings
{
    private const string PortalServiceName = "org.freedesktop.portal.Desktop";
    private const string PortalObjectPath = "/org/freedesktop/portal/desktop";
    private const string PortalSettingsInterface = "org.freedesktop.portal.Settings";

    private const string FreedesktopAppearanceNamespace = "org.freedesktop.appearance";
    private const string ReducedMotionKey = "reduced-motion";
    private const string GnomeInterfaceNamespace = "org.gnome.desktop.interface";
    private const string EnableAnimationsKey = "enable-animations";
    private const string KdeGlobalsNamespace = "org.kde.kdeglobals.KDE";
    private const string AnimationDurationFactorKey = "AnimationDurationFactor";

    private static readonly TimeSpan PortalTimeout = TimeSpan.FromSeconds(2);

    /// <inheritdoc />
    public bool IsReducedMotionPreferred => Volatile.Read(ref _isReducedMotionPreferred) != 0;

    /// <inheritdoc />
    public event EventHandler<bool>? ReducedMotionPreferredChanged;

    private bool IsDisposed => Volatile.Read(ref _isDisposed) != 0;

    private DBusConnection? _connection;
    private IDisposable? _settingsWatch;
    private int _isReducedMotionPreferred;
    private bool _hasAuthoritativePortalReducedMotion;
    private bool _isInitialized;
    private int _isDisposed;

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (IsDisposed || _isInitialized) return;
        _isInitialized = true;

        if (desktopServices.Kind == LinuxDesktopKind.Headless)
        {
            return;
        }

        // Start with cheap env/config fallback so startup is never blocked when no portal answers.
        UpdatePreference(ReadFallbackPreference());

        var address = DBusAddress.Session;
        if (string.IsNullOrWhiteSpace(address))
        {
            return;
        }

        try
        {
            var connection = new DBusConnection(address);
            _connection = connection;
            if (IsDisposed)
            {
                DisposePortalConnection();
                return;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(PortalTimeout);

            var hasPortalValue = false;
            var reducedMotion = await TryReadPortalSettingAsync(
                connection,
                FreedesktopAppearanceNamespace,
                ReducedMotionKey,
                ParseFreedesktopReducedMotion,
                timeoutCts.Token).ConfigureAwait(false);
            if (reducedMotion.HasValue)
            {
                _hasAuthoritativePortalReducedMotion = true;
                UpdatePreference(reducedMotion.Value);
                hasPortalValue = true;
            }
            else
            {
                var gnomeAnimations = await TryReadPortalSettingAsync(
                    connection,
                    GnomeInterfaceNamespace,
                    EnableAnimationsKey,
                    ParseGnomeEnableAnimations,
                    timeoutCts.Token).ConfigureAwait(false);
                if (gnomeAnimations.HasValue)
                {
                    UpdatePreference(gnomeAnimations.Value);
                    hasPortalValue = true;
                }
                else
                {
                    var kdeFactor = await TryReadPortalSettingAsync(
                        connection,
                        KdeGlobalsNamespace,
                        AnimationDurationFactorKey,
                        ParseKdeAnimationDurationFactor,
                        timeoutCts.Token).ConfigureAwait(false);
                    if (kdeFactor.HasValue)
                    {
                        UpdatePreference(kdeFactor.Value);
                        hasPortalValue = true;
                    }
                }
            }

            if (IsDisposed)
            {
                DisposePortalConnection();
                return;
            }

            var watch = await connection.AddMatchAsync(
                new MatchRule
                {
                    Type = MessageType.Signal,
                    Sender = PortalServiceName,
                    Path = PortalObjectPath,
                    Interface = PortalSettingsInterface,
                    Member = "SettingChanged",
                },
                static (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    return (
                        Namespace: reader.ReadString(),
                        Key: reader.ReadString(),
                        Value: reader.ReadVariantValue());
                },
                HandleSettingChangedNotification,
                emitOnCapturedContext: false,
                flags: ObserverFlags.None,
                state: null).ConfigureAwait(false);

            if (IsDisposed)
            {
                watch.Dispose();
                DisposePortalConnection();
                return;
            }

            _settingsWatch = watch;

            if (!hasPortalValue && !IsDisposed)
            {
                UpdatePreference(ReadFallbackPreference());
            }
        }
        catch (Exception exception)
        {
            Log.Debug(exception, "Failed to subscribe to XDG Desktop Portal reduced-motion settings.");
            DisposePortalConnection();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0) return;
        DisposePortalConnection();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private void DisposePortalConnection()
    {
        Interlocked.Exchange(ref _settingsWatch, null)?.Dispose();
        Interlocked.Exchange(ref _connection, null)?.Dispose();
    }

    private void HandleSettingChangedNotification(
        Notification<(string Namespace, string Key, VariantValue Value)> notification)
    {
        if (IsDisposed || !notification.HasValue) return;

        var (ns, key, value) = notification.Value;
        bool? parsed = null;
        if (ns == FreedesktopAppearanceNamespace && key == ReducedMotionKey)
        {
            parsed = ParseFreedesktopReducedMotion(value);
            if (parsed.HasValue)
            {
                _hasAuthoritativePortalReducedMotion = true;
            }
        }
        else if (!_hasAuthoritativePortalReducedMotion && ns == GnomeInterfaceNamespace && key == EnableAnimationsKey)
        {
            parsed = ParseGnomeEnableAnimations(value);
        }
        else if (!_hasAuthoritativePortalReducedMotion && ns == KdeGlobalsNamespace && key == AnimationDurationFactorKey)
        {
            parsed = ParseKdeAnimationDurationFactor(value);
        }

        if (parsed is not { } next) return;

        // Never block the D-Bus reader thread with downstream UI listeners.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (!IsDisposed)
            {
                UpdatePreference(next);
            }
        });
    }

    private void UpdatePreference(bool next)
    {
        var nextInt = next ? 1 : 0;
        var previous = Interlocked.Exchange(ref _isReducedMotionPreferred, nextInt);
        if (previous != nextInt)
        {
            ReducedMotionPreferredChanged?.Invoke(this, next);
        }
    }

    private static async Task<bool?> TryReadPortalSettingAsync(
        DBusConnection connection,
        string @namespace,
        string key,
        Func<VariantValue, bool?> parser,
        CancellationToken cancellationToken)
    {
        try
        {
            var value = await connection.CallMethodAsync(
                CreateReadMessage(connection, "ReadOne", @namespace, key),
                static (message, _) => message.GetBodyReader().ReadVariantValue()).WaitAsync(cancellationToken).ConfigureAwait(false);
            return parser(value);
        }
        catch (DBusErrorReplyException exception) when (exception.ErrorName == "org.freedesktop.DBus.Error.UnknownMethod")
        {
            // Portal Settings v1 uses Read(ss) -> (v), wrapping the value in an extra variant.
            try
            {
                var wrapped = await connection.CallMethodAsync(
                    CreateReadMessage(connection, "Read", @namespace, key),
                    static (message, _) => message.GetBodyReader().ReadVariantValue()).WaitAsync(cancellationToken).ConfigureAwait(false);
                return parser(UnwrapVariant(wrapped));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }
        catch
        {
            return null;
        }
    }

    private static MessageBuffer CreateReadMessage(DBusConnection connection, string method, string @namespace, string key)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: PortalServiceName,
            path: PortalObjectPath,
            @interface: PortalSettingsInterface,
            member: method,
            signature: "ss");
        writer.WriteString(@namespace);
        writer.WriteString(key);
        return writer.CreateMessage();
    }

    private static VariantValue UnwrapVariant(VariantValue value) =>
        value.Type == VariantValueType.Variant ? value.GetVariantValue() : value;

    private static bool? ParseFreedesktopReducedMotion(VariantValue value)
    {
        value = UnwrapVariant(value);
        return value.Type switch
        {
            VariantValueType.UInt32 => value.GetUInt32() == 1u,
            VariantValueType.Int32 => value.GetInt32() == 1,
            _ => null,
        };
    }

    private static bool? ParseGnomeEnableAnimations(VariantValue value)
    {
        value = UnwrapVariant(value);
        return value.Type == VariantValueType.Bool ? !value.GetBool() : null;
    }

    private static bool? ParseKdeAnimationDurationFactor(VariantValue value)
    {
        value = UnwrapVariant(value);
        return value.Type switch
        {
            VariantValueType.Double => value.GetDouble() <= 0d,
            VariantValueType.String when double.TryParse(
                value.GetString(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var factor) => factor <= 0d,
            _ => null,
        };
    }

    private static bool ReadFallbackPreference()
    {
        var gtkEnv = Environment.GetEnvironmentVariable("GTK_ENABLE_ANIMATIONS");
        if (string.Equals(gtkEnv, "0", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(gtkEnv, "false", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(configHome))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home)) return false;
            configHome = Path.Combine(home, ".config");
        }

        if (TryReadIniBoolean(Path.Combine(configHome, "gtk-4.0", "settings.ini"), "Settings", "gtk-enable-animations") is false ||
            TryReadIniBoolean(Path.Combine(configHome, "gtk-3.0", "settings.ini"), "Settings", "gtk-enable-animations") is false)
        {
            return true;
        }

        return TryReadIniDouble(Path.Combine(configHome, "kdeglobals"), "KDE", "AnimationDurationFactor") is <= 0d;
    }

    private static bool? TryReadIniBoolean(string path, string section, string key)
    {
        var raw = TryReadIniValue(path, section, key);
        if (raw is null) return null;
        if (raw is "0" || string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)) return false;
        if (raw is "1" || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)) return true;
        return null;
    }

    private static double? TryReadIniDouble(string path, string section, string key)
    {
        var raw = TryReadIniValue(path, section, key);
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private static string? TryReadIniValue(string path, string section, string key)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var isInTargetSection = false;
            foreach (var rawLine in File.ReadLines(path))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] is '#' or ';') continue;
                if (line[0] == '[' && line[^1] == ']')
                {
                    isInTargetSection = string.Equals(line[1..^1].Trim(), section, StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!isInTargetSection) continue;
                var separator = line.IndexOf('=');
                if (separator <= 0) continue;
                var currentKey = line[..separator].Trim();
                if (string.Equals(currentKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    return line[(separator + 1)..].Trim();
                }
            }
        }
        catch
        {
            // Ignore unreadable or malformed desktop config files.
        }

        return null;
    }
}
