using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using OpenTelemetry;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using PuppeteerSharp;
using Sentry.Serilog;

namespace Everywhere.Common;

public static partial class Telemetry
{
    /// <summary>
    /// Environment variable that disables all telemetry (Sentry diagnostics and anonymous activity pings)
    /// when set to <c>1</c>, <c>true</c>, or <c>yes</c>.
    /// </summary>
    public const string DisableEnvironmentVariable = "EVERYWHERE_DISABLE_TELEMETRY";

    /// <summary>
    /// Standard Console Do Not Track environment variable that disables all telemetry when set to <c>1</c> or <c>true</c>.
    /// </summary>
    public const string DoNotTrackEnvironmentVariable = "DO_NOT_TRACK";

    /// <summary>
    /// Gets whether all telemetry (Sentry diagnostics and anonymous activity pings) is disabled by process environment variables.
    /// </summary>
    public static bool IsDisabledByEnvironment { get; }

    /// <summary>
    /// Gets or sets whether optional diagnostic telemetry (traces, metrics, breadcrumbs, and logs below Warning) is enabled.
    /// Disabling this does not stop essential crash/error reporting. Independent of <see cref="IsActivityDataEnabled"/>.
    /// </summary>
    public static bool IsDiagnosticDataEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets whether anonymous daily activity telemetry pings are enabled.
    /// Independent of <see cref="IsDiagnosticDataEnabled"/> and checked dynamically when events fire.
    /// </summary>
    public static bool IsActivityDataEnabled { get; set; } = true;

    static Telemetry()
    {
        var disableTelemetry = Environment.GetEnvironmentVariable(DisableEnvironmentVariable);
        var doNotTrack = Environment.GetEnvironmentVariable(DoNotTrackEnvironmentVariable);
        IsDisabledByEnvironment =
            string.Equals(disableTelemetry, "1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(disableTelemetry, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(disableTelemetry, "yes", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(doNotTrack, "1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(doNotTrack, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static SentryMeterListener? _sentryMeterListener;

#if DEBUG
    private const string EnvironmentName = "debug";
    private const double TraceSampleRate = 1.0;
#else
    private const string EnvironmentName = "stable";
    private const double TraceSampleRate = 0.2;
#endif

    /// <summary>
    /// Initializes SDK event reporting and the separate OTLP tracing pipeline for the main application process.
    /// </summary>
    public static void Initialize()
    {
        if (string.IsNullOrEmpty(SentryDsn) || IsDisabledByEnvironment) return;

        var sentry = SentrySdk.Init(ConfigureSentry);

        SentrySdk.ConfigureScope(scope =>
        {
            scope.User.Id = RuntimeConstants.DeviceId;
            scope.User.Username = null;
            scope.User.IpAddress = null;
            scope.User.Email = null;
        });

        var traceProvider = CreateTraceProviderBuilder().AddSentryOtlpExporter(SentryDsn).Build();

        // Start listening to System.Diagnostics.Metrics and forwarding to Sentry.
        // Measurements are suppressed when IsDiagnosticDataEnabled is false.
        _sentryMeterListener = new SentryMeterListener();

        AppDomain.CurrentDomain.ProcessExit += delegate
        {
            _sentryMeterListener.Dispose();
            traceProvider.Dispose();
            sentry.Dispose();
        };
    }

    private static void ConfigureSentry(SentryOptions options)
    {
        options.Dsn = SentryDsn;
        options.AutoSessionTracking = true;
        options.IsGlobalModeEnabled = true;
        options.Environment = EnvironmentName;
        options.Release = RuntimeConstants.Version.ToString();
#if DEBUG
        options.Debug = true;
#endif
        options.UseOtlp();
        options.UseSerilog();
        options.SetBeforeSend(evt =>
            evt.Exception.Segregate()
                .AsValueEnumerable()
                .Any(e => e is
                    OperationCanceledException or
                    TimeoutException or
                    HandledException { IsExpected: true } or
                    PuppeteerException) ? // No one knows why PuppeteerSharp throws so many exceptions and leave them unhandled in Task.Run
                null :
                evt);
        options.SetBeforeBreadcrumb(breadcrumb => IsDiagnosticDataEnabled ? breadcrumb : null);
        options.SetBeforeSendLog(log => IsDiagnosticDataEnabled || log.Level >= SentryLogLevel.Warning ? log : null);
    }

    private static TracerProviderBuilder CreateTraceProviderBuilder()
    {
        return Sdk
            .CreateTracerProviderBuilder()
            .AddSource("Everywhere.*")
            .SetResourceBuilder(
                ResourceBuilder.CreateDefault()
                    .AddService("Everywhere", serviceVersion: RuntimeConstants.Version.ToString())
                    .AddAttributes([new KeyValuePair<string, object>("deployment.environment.name", EnvironmentName)]))
            .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(TraceSampleRate)))
            // This processor must run before the exporter's batch processor accepts an ended span.
            .AddProcessor(new SentryTraceProcessor());
    }

    private sealed class SentryTraceProcessor : BaseProcessor<Activity>
    {
        /// <inheritdoc />
        public override void OnStart(Activity activity)
        {
            // SDK scope fields are not automatically copied into the separate OTLP payload.
            activity.SetTag("user.id", RuntimeConstants.DeviceId);
        }

        /// <inheritdoc />
        public override void OnEnd(Activity activity)
        {
            if (!IsDiagnosticDataEnabled)
            {
                // Recheck at completion: the user may have opted out while this span was running.
                activity.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
            }
        }
    }

    /// <summary>
    /// Bridges <see cref="System.Diagnostics.Metrics"/> instruments to Sentry Metrics API.
    /// Listens on all meters whose name starts with "Everywhere." and forwards measurements
    /// to SentrySdk.Metrics.
    /// </summary>
    /// <remarks>
    /// Sentry currently has no native OpenTelemetry Metrics export, so we use
    /// <see cref="MeterListener"/> to manually bridge the gap. When Sentry adds native support,
    /// this class can be replaced with a standard OTel MeterProvider exporter.
    /// </remarks>
    private sealed class SentryMeterListener : IDisposable
    {
        private readonly MeterListener _listener;

        public SentryMeterListener()
        {
            _listener = new MeterListener
            {
                InstrumentPublished = OnInstrumentPublished,
            };

            _listener.SetMeasurementEventCallback<byte>(OnMeasurement);
            _listener.SetMeasurementEventCallback<short>(OnMeasurement);
            _listener.SetMeasurementEventCallback<int>(OnMeasurement);
            _listener.SetMeasurementEventCallback<long>(OnMeasurement);
            _listener.SetMeasurementEventCallback<float>(OnMeasurement);
            _listener.SetMeasurementEventCallback<double>(OnMeasurement);

            _listener.Start();
        }

        private static void OnInstrumentPublished(Instrument instrument, MeterListener listener)
        {
            if (instrument.Meter.Name.StartsWith("Everywhere.", StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        }

        private static void OnMeasurement<T>(
            Instrument instrument,
            T measurement,
            ReadOnlySpan<KeyValuePair<string, object?>> tags,
            object? state) where T : struct
        {
            if (!IsDiagnosticDataEnabled) return;

            var maxPossibleLength = tags.Length + 1;
            var buffer = ArrayPool<KeyValuePair<string, object>>.Shared.Rent(maxPossibleLength);

            try
            {
                var written = 0;
                buffer[written++] = new KeyValuePair<string, object>("user.id", RuntimeConstants.DeviceId);
                foreach (var tag in tags.AsValueEnumerable())
                {
                    if (tag.Value is not null)
                    {
                        buffer[written++] = new KeyValuePair<string, object>(tag.Key, tag.Value);
                    }
                }

                switch (instrument)
                {
                    case Counter<T>:
                    {
                        SentrySdk.Metrics.EmitCounter(instrument.Name, measurement, buffer.AsSpan(0, written));
                        break;
                    }
                    case Histogram<T>:
                    {
                        SentrySdk.Metrics.EmitDistribution(instrument.Name, measurement, MapUnit(instrument.Unit), buffer.AsSpan(0, written));
                        break;
                    }
                    case Gauge<T>:
                    {
                        SentrySdk.Metrics.EmitGauge(instrument.Name, measurement, MapUnit(instrument.Unit), buffer.AsSpan(0, written));
                        break;
                    }
                }
            }
            finally
            {
                ArrayPool<KeyValuePair<string, object>>.Shared.Return(buffer);
            }
        }

        /// <summary>
        /// Maps instrument unit strings to Sentry <see cref="MeasurementUnit"/>.
        /// </summary>
        private static MeasurementUnit MapUnit(string? unit) => unit switch
        {
            "ns" => MeasurementUnit.Duration.Nanosecond,
            "μs" => MeasurementUnit.Duration.Microsecond,
            "ms" => MeasurementUnit.Duration.Millisecond,
            "s" or "second" => MeasurementUnit.Duration.Second,
            "m" or "minute" => MeasurementUnit.Duration.Minute,
            "h" or "hour" => MeasurementUnit.Duration.Hour,
            "d" or "day" => MeasurementUnit.Duration.Day,
            "w" or "week" => MeasurementUnit.Duration.Week,
            "%" or "ratio" => MeasurementUnit.Fraction.Ratio,
            "/" or "percent" => MeasurementUnit.Fraction.Percent,
            null => MeasurementUnit.None,
            _ => MeasurementUnit.Custom(unit),
        };

        public void Dispose()
        {
            _listener.Dispose();
        }
    }
}