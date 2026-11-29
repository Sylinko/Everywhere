using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Extensions;
using Everywhere.Interop;
using Microsoft.Extensions.Logging;

namespace Everywhere.Cloud;

/// <summary>
/// Sends anonymous, rotating-period three-tier telemetry pings (<c>alive</c>, <c>active</c>, and <c>engaged</c>)
/// to Everywhere Cloud without coupling to application business services.
/// </summary>
public sealed partial class ActivityTelemetryService(
    IHttpClientFactory httpClientFactory,
    PersistentState persistentState,
    INativeHelper nativeHelper,
    ILogger<ActivityTelemetryService> logger
) : IAsyncInitializer, IDisposable
{
    /// <summary>
    /// Names the unauthenticated HTTP client used for anonymous telemetry pings.
    /// </summary>
    public const string HttpClientName = "ActivityTelemetryService.Anonymous";

    /// <summary>
    /// Environment variable that disables anonymous daily activity telemetry when set to <c>1</c>, <c>true</c>, or <c>yes</c>.
    /// </summary>
    public const string DisableEnvironmentVariable = "EVERYWHERE_DISABLE_TELEMETRY";

    /// <summary>
    /// Two-part schema version (<c>major.minor</c>) identifying the telemetry payload contract and event definitions.
    /// </summary>
    public const string CurrentSchemaVersion = "1.0";

    /// <inheritdoc />
    static AsyncInitializerIndex IAsyncInitializer.Index => AsyncInitializerIndex.Startup;

    private const string ActivitySourcePrefix = "Everywhere.";
    private const string EngagedActivityName = "gen_ai.invoke_agent";
    private const int StartupAliveMaxJitterSeconds = 60;

    private static readonly TimeSpan StartupAliveDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PeriodicCheckInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(15);
    private static readonly string CurrentVersion = SanitizeVersion(RuntimeConstants.Version.ToString());

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    // Per-event-tier UTC tick deadline until which triggers short-circuit lock-free:
    // - long.MaxValue while a ping is in flight or telemetry is disabled;
    // - next UTC midnight once reported for the current UTC day and app version;
    // - DateTime.UtcNow.Ticks + FailureCooldown.Ticks after a failed attempt.
    private readonly long[] _suppressUntilTicks =
    [
        ResolveInitialSuppressUntilTicks(persistentState.TelemetryLastAliveDate),
        ResolveInitialSuppressUntilTicks(persistentState.TelemetryLastActiveDate),
        ResolveInitialSuppressUntilTicks(persistentState.TelemetryLastEngagedDate)
    ];

    private Timer? _timer;
    private IDisposable? _keyDownSubscription;
    private IDisposable? _pointerPressedSubscription;
    private ActivityListener? _activityListener;
    private volatile bool _isDisabled;
    private volatile bool _isDisposed;

    /// <inheritdoc />
    public Task InitializeAsync(CancellationToken cancellationToken)
    {
#if DEBUG
        return Task.CompletedTask;

        // ReSharper disable HeuristicUnreachableCode
#pragma warning disable CS0162
#endif

        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_isDisposed) return Task.CompletedTask;

            _isDisabled = IsDisabledByEnvironment();
            if (_isDisabled) return Task.CompletedTask;

            _keyDownSubscription = InputElement.KeyDownEvent.AddClassHandler<TopLevel>(
                HandleUserInput,
                RoutingStrategies.Tunnel,
                handledEventsToo: true);
            _pointerPressedSubscription = InputElement.PointerPressedEvent.AddClassHandler<TopLevel>(
                HandleUserInput,
                RoutingStrategies.Tunnel,
                handledEventsToo: true);

            _activityListener = new ActivityListener
            {
                ShouldListenTo = static source => source.Name.StartsWith(ActivitySourcePrefix, StringComparison.Ordinal),
                Sample = SampleActivity
            };
            ActivitySource.AddActivityListener(_activityListener);

            var initialDelay = StartupAliveDelay + TimeSpan.FromSeconds(Random.Shared.Next(0, StartupAliveMaxJitterSeconds));
            _timer = new Timer(
                static state =>
                {
                    if (state is ActivityTelemetryService service)
                    {
                        service.TrySchedulePing(TelemetryEventKind.Alive);
                    }
                },
                this,
                initialDelay,
                PeriodicCheckInterval);
        }

        return Task.CompletedTask;

#if DEBUG
#pragma warning restore CS0162
#endif

        static bool IsDisabledByEnvironment()
        {
            var value = Environment.GetEnvironmentVariable(DisableEnvironmentVariable);
            return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Timer? timer;
        IDisposable? keyDownSubscription;
        IDisposable? pointerPressedSubscription;
        ActivityListener? activityListener;

        lock (_gate)
        {
            if (_isDisposed) return;
            _isDisposed = true;
            timer = _timer;
            keyDownSubscription = _keyDownSubscription;
            pointerPressedSubscription = _pointerPressedSubscription;
            activityListener = _activityListener;
            _timer = null;
            _keyDownSubscription = null;
            _pointerPressedSubscription = null;
            _activityListener = null;
        }

        keyDownSubscription?.Dispose();
        pointerPressedSubscription?.Dispose();
        activityListener?.Dispose();
        timer?.Dispose();
        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    private static string ComputeRotatingId(string seed, string period)
    {
        var inputBytes = Encoding.UTF8.GetBytes($"{seed}:{period}");
        var hash = SHA256.HashData(inputBytes);
        return Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }

    private static string GetTenureBucket(DateOnly firstSeenUtc, DateOnly todayUtc)
    {
        var days = todayUtc.DayNumber - firstSeenUtc.DayNumber;
        return days switch
        {
            <= 0 => "day0",
            1 => "day1",
            <= 6 => "day2_6",
            <= 29 => "day7_29",
            _ => "day30_plus"
        };
    }

    private void HandleUserInput(TopLevel sender, RoutedEventArgs args)
    {
        TrySchedulePing(TelemetryEventKind.Active);
    }

    private ActivitySamplingResult SampleActivity(ref ActivityCreationOptions<ActivityContext> options)
    {
        if (string.Equals(options.Name, EngagedActivityName, StringComparison.Ordinal))
        {
            TrySchedulePing(TelemetryEventKind.Engaged);
        }

        // Never allocate Activity instances or alter OpenTelemetry/Sentry sampling decisions.
        return ActivitySamplingResult.None;
    }

    private static long GetNextUtcMidnightTicks(DateOnly utcDate) => (utcDate.DayNumber + 1L) * TimeSpan.TicksPerDay;

    private static long ResolveInitialSuppressUntilTicks(string? persistedStamp)
    {
        if (string.IsNullOrWhiteSpace(persistedStamp)) return 0;

        var separatorIndex = persistedStamp.IndexOf('|');
        if (separatorIndex <= 0 || !persistedStamp.AsSpan(separatorIndex + 1).SequenceEqual(CurrentVersion))
        {
            return 0;
        }

        if (!DateOnly.TryParseExact(
                persistedStamp.AsSpan(0, separatorIndex),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsedDate))
        {
            return 0;
        }

        return parsedDate == DateOnly.FromDateTime(DateTime.UtcNow) ? GetNextUtcMidnightTicks(parsedDate) : 0;
    }

    private void TrySchedulePing(TelemetryEventKind kind)
    {
        if (_isDisposed || _isDisabled) return;

        var index = (int)kind;
        var utcNowTicks = DateTime.UtcNow.Ticks;
        if (utcNowTicks < Volatile.Read(ref _suppressUntilTicks[index])) return;

        TelemetryPingPayload? payload;
        string dedupeKey;
        long nextUtcMidnightTicks;
        CancellationToken cancellationToken;

        lock (_gate)
        {
            if (_isDisposed || _isDisabled) return;

            utcNowTicks = DateTime.UtcNow.Ticks;
            if (utcNowTicks < Volatile.Read(ref _suppressUntilTicks[index])) return;

            var today = DateOnly.FromDayNumber((int)(utcNowTicks / TimeSpan.TicksPerDay));
            var todayText = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            dedupeKey = $"{todayText}|{CurrentVersion}";
            nextUtcMidnightTicks = GetNextUtcMidnightTicks(today);

            var firstSeen = EnsureFirstSeenDate(today, todayText);
            if (string.Equals(GetPersistedDedupeKey(kind), dedupeKey, StringComparison.Ordinal))
            {
                Volatile.Write(ref _suppressUntilTicks[index], nextUtcMidnightTicks);
                return;
            }

            Volatile.Write(ref _suppressUntilTicks[index], long.MaxValue);
            cancellationToken = _shutdown.Token;
            payload = BuildPayload(kind, firstSeen, today, todayText, CurrentVersion);
        }

        SendPingAsync(kind, payload, dedupeKey, nextUtcMidnightTicks, cancellationToken).Detach(logger.ToExceptionHandler());
    }

    private string? GetPersistedDedupeKey(TelemetryEventKind kind) => kind switch
    {
        TelemetryEventKind.Alive => persistentState.TelemetryLastAliveDate,
        TelemetryEventKind.Active => persistentState.TelemetryLastActiveDate,
        TelemetryEventKind.Engaged => persistentState.TelemetryLastEngagedDate,
        _ => null
    };

    private void SetPersistedDedupeKey(TelemetryEventKind kind, string dedupeKey)
    {
        switch (kind)
        {
            case TelemetryEventKind.Alive:
                persistentState.TelemetryLastAliveDate = dedupeKey;
                break;
            case TelemetryEventKind.Active:
                persistentState.TelemetryLastActiveDate = dedupeKey;
                break;
            case TelemetryEventKind.Engaged:
                persistentState.TelemetryLastEngagedDate = dedupeKey;
                break;
        }
    }

    private void CompleteInFlightPing(
        TelemetryEventKind kind,
        bool hasBaseAddress,
        bool isSucceeded,
        string dedupeKey,
        long nextUtcMidnightTicks
    )
    {
        var index = (int)kind;
        if (!hasBaseAddress)
        {
            Volatile.Write(ref _suppressUntilTicks[index], long.MaxValue);
            return;
        }

        if (!isSucceeded)
        {
            Volatile.Write(ref _suppressUntilTicks[index], DateTime.UtcNow.Ticks + FailureCooldown.Ticks);
            return;
        }

        if (!_isDisposed)
        {
            SetPersistedDedupeKey(kind, dedupeKey);
        }

        Volatile.Write(ref _suppressUntilTicks[index], nextUtcMidnightTicks);
    }

    private DateOnly EnsureFirstSeenDate(DateOnly today, string todayText)
    {
        var existing = persistentState.TelemetryFirstSeenDate;
        if (DateOnly.TryParseExact(existing, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed;
        }

        persistentState.TelemetryFirstSeenDate = todayText;
        return today;
    }

    private async Task SendPingAsync(
        TelemetryEventKind kind,
        TelemetryPingPayload payload,
        string dedupeKey,
        long nextUtcMidnightTicks,
        CancellationToken cancellationToken
    )
    {
        var isSucceeded = false;
        var hasBaseAddress = true;
        try
        {
            using var client = httpClientFactory.CreateClient(HttpClientName);
            if (client.BaseAddress is null)
            {
                hasBaseAddress = false;
                DisableBecauseUnconfigured();
                return;
            }

            using var content = JsonContent.Create(payload, TelemetryJsonSerializerContext.Default.TelemetryPingPayload);
            using var response = await client.PostAsync("telemetry/v1/ping", content, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                LogTelemetryPingEventReturnedStatusCode(payload.Event, (int)response.StatusCode);
                return;
            }

            isSucceeded = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            // Keep offline/transient failures at Debug level so they do not emit Sentry warnings or errors.
            LogFailedToSendAnonymousTelemetryPingEvent(payload.Event, exception);
        }
        finally
        {
            lock (_gate)
            {
                CompleteInFlightPing(kind, hasBaseAddress, isSucceeded, dedupeKey, nextUtcMidnightTicks);
            }
        }
    }

    private void DisableBecauseUnconfigured()
    {
        Timer? timer;
        IDisposable? keyDownSubscription;
        IDisposable? pointerPressedSubscription;
        ActivityListener? activityListener;

        lock (_gate)
        {
            _isDisabled = true;
            timer = _timer;
            keyDownSubscription = _keyDownSubscription;
            pointerPressedSubscription = _pointerPressedSubscription;
            activityListener = _activityListener;
            _timer = null;
            _keyDownSubscription = null;
            _pointerPressedSubscription = null;
            _activityListener = null;
        }

        keyDownSubscription?.Dispose();
        pointerPressedSubscription?.Dispose();
        activityListener?.Dispose();
        timer?.Dispose();
    }

    private TelemetryPingPayload BuildPayload(
        TelemetryEventKind kind,
        DateOnly firstSeen,
        DateOnly today,
        string todayText,
        string version
    )
    {
        var seed = RuntimeConstants.DeviceId;
        var todayUtcDateTime = today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var weekText = $"{ISOWeek.GetYear(todayUtcDateTime):D4}-W{ISOWeek.GetWeekOfYear(todayUtcDateTime):D2}";
        var monthText = today.ToString("yyyy-MM", CultureInfo.InvariantCulture);

        return new TelemetryPingPayload(
            SchemaVersion: CurrentSchemaVersion,
            Event: kind switch
            {
                TelemetryEventKind.Alive => "alive",
                TelemetryEventKind.Active => "active",
                TelemetryEventKind.Engaged => "engaged",
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            },
            DayId: ComputeRotatingId(seed, todayText),
            WeekId: ComputeRotatingId(seed, weekText),
            MonthId: ComputeRotatingId(seed, monthText),
            Version: version,
            Channel: ResolveChannel(),
            Distribution: SanitizeDistribution(nativeHelper.DistributionChannel),
            Os: ResolveOs(),
            OsVersion: SanitizeOsVersion(Environment.OSVersion.Version.ToString()),
            Arch: ResolveArch(),
            Locale: SanitizeLocale(LocaleManager.CurrentLocale.ToCultureInfo().Name),
            Tenure: GetTenureBucket(firstSeen, today));
    }

    private static string ResolveChannel()
    {
#if DEBUG
        return "debug";
#else
        return RuntimeConstants.Version.Channel switch
        {
            UpdateChannel.Stable => "stable",
            UpdateChannel.Canary => "canary",
            _ => "unknown"
        };
#endif
    }

    private static string ResolveOs()
    {
        if (OperatingSystem.IsWindows()) return "windows";
        if (OperatingSystem.IsMacOS()) return "macos";
        if (OperatingSystem.IsLinux()) return "linux";
        return "unknown";
    }

    private static string ResolveArch() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "x64",
        Architecture.Arm64 => "arm64",
        Architecture.X86 => "x86",
        Architecture.Arm => "arm",
        _ => "unknown"
    };

    private static string SanitizeVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return "0.0.0";

        var trimmed = version.Trim();
        if (trimmed.Length is 0 or > 64) return "0.0.0";

        foreach (var ch in trimmed)
        {
            if (ch is not ((>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '.' or '_' or '+' or '-'))
            {
                return "0.0.0";
            }
        }

        return trimmed;
    }

    private static string SanitizeDistribution(string? distribution)
    {
        if (string.IsNullOrWhiteSpace(distribution)) return "unknown";

        var normalized = distribution.Trim().ToLowerInvariant();
        if (normalized.Length is 0 or > 32) return "unknown";

        foreach (var ch in normalized)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
            {
                return "unknown";
            }
        }

        return normalized;
    }

    private static string SanitizeOsVersion(string? osVersion)
    {
        if (string.IsNullOrWhiteSpace(osVersion)) return "unknown";
        var trimmed = osVersion.Trim();
        if (trimmed.Length > 64) trimmed = trimmed[..64];

        foreach (var ch in trimmed)
        {
            if (ch is < ' ' or > '~') return "unknown";
        }

        return trimmed;
    }

    private static string SanitizeLocale(string? locale)
    {
        if (string.IsNullOrWhiteSpace(locale)) return "en";
        var trimmed = locale.Trim();
        if (trimmed.Length is < 2 or > 32) return "en";

        foreach (var ch in trimmed)
        {
            if (ch is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-'))
            {
                return "en";
            }
        }

        return trimmed;
    }

    private enum TelemetryEventKind
    {
        Alive,
        Active,
        Engaged
    }

    internal sealed record TelemetryPingPayload(
        [property: JsonPropertyName("schemaVersion")] string SchemaVersion,
        [property: JsonPropertyName("event")] string Event,
        [property: JsonPropertyName("dayId")] string DayId,
        [property: JsonPropertyName("weekId")] string WeekId,
        [property: JsonPropertyName("monthId")] string MonthId,
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("channel")] string Channel,
        [property: JsonPropertyName("distribution")] string Distribution,
        [property: JsonPropertyName("os")] string Os,
        [property: JsonPropertyName("osVersion")] string OsVersion,
        [property: JsonPropertyName("arch")] string Arch,
        [property: JsonPropertyName("locale")] string Locale,
        [property: JsonPropertyName("tenure")] string Tenure
    );

    [JsonSerializable(typeof(TelemetryPingPayload))]
    private sealed partial class TelemetryJsonSerializerContext : JsonSerializerContext;

    [LoggerMessage(LogLevel.Debug, "Telemetry ping {Event} returned HTTP {StatusCode}.")]
    partial void LogTelemetryPingEventReturnedStatusCode(string @event, int statusCode);

    [LoggerMessage(LogLevel.Debug, "Failed to send anonymous telemetry ping {Event}.")]
    partial void LogFailedToSendAnonymousTelemetryPingEvent(string @event, Exception exception);
}
