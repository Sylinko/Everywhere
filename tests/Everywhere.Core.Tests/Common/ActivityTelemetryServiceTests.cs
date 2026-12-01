using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Interop;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Everywhere.Core.Tests.Common;

[NonParallelizable]
public sealed class ActivityTelemetryServiceTests
{
    private bool _previousIsActivityTelemetryEnabled;

    [SetUp]
    public void SetUp()
    {
        _previousIsActivityTelemetryEnabled = Telemetry.IsActivityDataEnabled;
        Telemetry.IsActivityDataEnabled = true;
    }

    [TearDown]
    public void TearDown()
    {
        Telemetry.IsActivityDataEnabled = _previousIsActivityTelemetryEnabled;
    }

    [Test]
    public void ComputeRotatingId_WhenPeriodChanges_RotatesAndHidesDeviceId()
    {
        var method = typeof(ActivityTelemetryService).GetMethod("ComputeRotatingId", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new AssertionException("Missing ComputeRotatingId method.");
        string Compute(string seed, string period) => (string)(method.Invoke(null, [seed, period])
            ?? throw new AssertionException("ComputeRotatingId returned null."));

        var seed = "0194b4d2-8a4c-7c1e-9a20-123456789abc";
        var day1 = Compute(seed, "2026-11-28");
        var day1Again = Compute(seed, "2026-11-28");
        var day2 = Compute(seed, "2026-11-29");
        var week = Compute(seed, "2026-W48");
        var month = Compute(seed, "2026-11");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(day1, Has.Length.EqualTo(16));
            Assert.That(day1, Does.Match("^[0-9a-f]{16}$"));
            Assert.That(day1Again, Is.EqualTo(day1));
            Assert.That(day2, Is.Not.EqualTo(day1));
            Assert.That(week, Is.Not.EqualTo(day1));
            Assert.That(month, Is.Not.EqualTo(day1));
            Assert.That(week, Is.Not.EqualTo(month));
            Assert.That(day1, Does.Not.Contain("0194b4d2"));
        }
    }

    [Test]
    public void GetTenureBucket_AcrossInstallAges_MapsExpectedBuckets()
    {
        var method = typeof(ActivityTelemetryService).GetMethod("GetTenureBucket", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new AssertionException("Missing GetTenureBucket method.");
        string Bucket(DateOnly firstSeenUtc, DateOnly todayUtc) => (string)(method.Invoke(null, [firstSeenUtc, todayUtc])
            ?? throw new AssertionException("GetTenureBucket returned null."));

        var firstSeen = new DateOnly(2026, 11, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Bucket(firstSeen, new DateOnly(2026, 10, 31)), Is.EqualTo("day0"));
            Assert.That(Bucket(firstSeen, new DateOnly(2026, 11, 1)), Is.EqualTo("day0"));
            Assert.That(Bucket(firstSeen, new DateOnly(2026, 11, 2)), Is.EqualTo("day1"));
            Assert.That(Bucket(firstSeen, new DateOnly(2026, 11, 7)), Is.EqualTo("day2_6"));
            Assert.That(Bucket(firstSeen, new DateOnly(2026, 11, 8)), Is.EqualTo("day7_29"));
            Assert.That(Bucket(firstSeen, new DateOnly(2026, 12, 1)), Is.EqualTo("day30_plus"));
        }
    }

    [Test]
    public async Task InvokeAgentActivity_WhenEnabled_SendsEngagedPingOncePerUtcDayWithoutAllocatingActivity()
    {
        var state = new PersistentState(new InMemoryKeyValueStorage());
        using var server = new RecordingTelemetryHttpFactory(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var nativeHelper = Substitute.For<INativeHelper>();
        nativeHelper.IsInstalled.Returns(true);
        nativeHelper.DistributionChannel.Returns("msstore");

        using var service = new ActivityTelemetryService(
            server,
            state,
            nativeHelper,
            NullLogger<ActivityTelemetryService>.Instance);
        await service.InitializeAsync(CancellationToken.None);

        using var source = new ActivitySource("Everywhere.Tests.ModelSession");
        using var ignoredTool = source.StartActivity("gen_ai.execute_tool");
        await Task.Delay(30);
        Assert.That(server.Requests, Is.Empty);

        using var activity = source.StartActivity("gen_ai.invoke_agent");
        await WaitForCountAsync(server.Requests, 1);
        await WaitForConditionAsync(() => state.TelemetryLastEngagedDate is not null);

        using var repeatActivity = source.StartActivity("gen_ai.invoke_agent");
        await Task.Delay(50);

        Assert.That(activity, Is.Null);
        Assert.That(server.Requests, Has.Count.EqualTo(1));
        var request = server.Requests.Single();
        using var payload = JsonDocument.Parse(request.Body);
        var root = payload.RootElement;
        var today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.Uri.AbsolutePath, Is.EqualTo("/telemetry/v1/ping"));
            Assert.That(request.HasAuthorization, Is.False);
            Assert.That(root.GetProperty("schemaVersion").GetString(), Is.EqualTo(ActivityTelemetryService.CurrentSchemaVersion));
            Assert.That(root.GetProperty("event").GetString(), Is.EqualTo("engaged"));
            Assert.That(root.GetProperty("version").GetString(), Is.EqualTo(RuntimeConstants.Version.ToString()));
            Assert.That(root.GetProperty("distribution").GetString(), Is.EqualTo("msstore"));
            Assert.That(root.GetProperty("tenure").GetString(), Is.EqualTo("day0"));
            Assert.That(root.GetProperty("dayId").GetString(), Does.Match("^[0-9a-f]{16}$"));
            Assert.That(root.GetProperty("weekId").GetString(), Does.Match("^[0-9a-f]{16}$"));
            Assert.That(root.GetProperty("monthId").GetString(), Does.Match("^[0-9a-f]{16}$"));
            Assert.That(state.TelemetryFirstSeenDate, Is.EqualTo(today));
            Assert.That(state.TelemetryLastEngagedDate, Is.EqualTo($"{today}|{RuntimeConstants.Version}"));
        }
    }

    [AvaloniaTest]
    public async Task WindowInput_WhenKeyPressed_SendsActivePingOncePerUtcDay()
    {
        var state = new PersistentState(new InMemoryKeyValueStorage());
        using var server = new RecordingTelemetryHttpFactory(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var nativeHelper = Substitute.For<INativeHelper>();
        nativeHelper.DistributionChannel.Returns("direct");

        using var service = new ActivityTelemetryService(
            server,
            state,
            nativeHelper,
            NullLogger<ActivityTelemetryService>.Instance);
        await service.InitializeAsync(CancellationToken.None);

        var window = new Window();
        try
        {
            window.Show();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(server.Requests, Is.Empty);

            window.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.A
            });
            await WaitForCountAsync(server.Requests, 1);
            await WaitForConditionAsync(() => state.TelemetryLastActiveDate is not null);

            window.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.B
            });
            await Task.Delay(50);

            Assert.That(server.Requests, Has.Count.EqualTo(1));
            using var payload = JsonDocument.Parse(server.Requests.Single().Body);
            Assert.That(payload.RootElement.GetProperty("event").GetString(), Is.EqualTo("active"));
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    public async Task InvokeAgentActivity_WhenVersionChangesSameUtcDay_ReportsNewVersion()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
        var state = new PersistentState(new InMemoryKeyValueStorage())
        {
            TelemetryFirstSeenDate = today,
            TelemetryLastEngagedDate = $"{today}|0.0.1-old"
        };
        using var server = new RecordingTelemetryHttpFactory(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var nativeHelper = Substitute.For<INativeHelper>();
        nativeHelper.DistributionChannel.Returns("direct");

        using var service = new ActivityTelemetryService(
            server,
            state,
            nativeHelper,
            NullLogger<ActivityTelemetryService>.Instance);
        await service.InitializeAsync(CancellationToken.None);

        using var source = new ActivitySource("Everywhere.Tests.ModelSession");
        using var activity = source.StartActivity("gen_ai.invoke_agent");
        await WaitForCountAsync(server.Requests, 1);
        await WaitForConditionAsync(() => state.TelemetryLastEngagedDate == $"{today}|{RuntimeConstants.Version}");

        Assert.That(server.Requests, Has.Count.EqualTo(1));
        using var payload = JsonDocument.Parse(server.Requests.Single().Body);
        Assert.That(payload.RootElement.GetProperty("version").GetString(), Is.EqualTo(RuntimeConstants.Version.ToString()));
    }

    [Test]
    public void SanitizeVersion_WhenInvalidCharactersOrLength_FallsBackToDefault()
    {
        var method = typeof(ActivityTelemetryService).GetMethod("SanitizeVersion", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new AssertionException("Missing SanitizeVersion method.");
        string Sanitize(string? value) => (string)(method.Invoke(null, [value])
            ?? throw new AssertionException("SanitizeVersion returned null."));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Sanitize("0.9.0-canary.20261124.30+abc"), Is.EqualTo("0.9.0-canary.20261124.30+abc"));
            Assert.That(Sanitize(" 1.2.3 "), Is.EqualTo("1.2.3"));
            Assert.That(Sanitize(null), Is.EqualTo("0.0.0"));
            Assert.That(Sanitize("1.0 bad"), Is.EqualTo("0.0.0"));
            Assert.That(Sanitize("1.0/beta"), Is.EqualTo("0.0.0"));
            Assert.That(Sanitize(new string('1', 65)), Is.EqualTo("0.0.0"));
        }
    }

    [Test]
    public async Task InvokeAgentActivity_WhenBaseAddressMissing_DisablesFurtherAttempts()
    {
        var state = new PersistentState(new InMemoryKeyValueStorage());
        using var server = new RecordingTelemetryHttpFactory(_ => new HttpResponseMessage(HttpStatusCode.NoContent), baseAddress: null);
        var nativeHelper = Substitute.For<INativeHelper>();
        nativeHelper.DistributionChannel.Returns("direct");

        using var service = new ActivityTelemetryService(
            server,
            state,
            nativeHelper,
            NullLogger<ActivityTelemetryService>.Instance);
        await service.InitializeAsync(CancellationToken.None);

        using var source = new ActivitySource("Everywhere.Tests.ModelSession");
        using var first = source.StartActivity("gen_ai.invoke_agent");
        await WaitForConditionAsync(() => server.CreateClientCount >= 1);
        await Task.Delay(50);

        using var second = source.StartActivity("gen_ai.invoke_agent");
        await Task.Delay(50);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(server.CreateClientCount, Is.EqualTo(1));
            Assert.That(server.Requests, Is.Empty);
            Assert.That(state.TelemetryLastEngagedDate, Is.Null);
        }
    }

    [Test]
    public async Task InvokeAgentActivity_WhenRequestFails_DoesNotPersistDateAndHonorsCooldown()
    {
        var state = new PersistentState(new InMemoryKeyValueStorage());
        using var server = new RecordingTelemetryHttpFactory(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var nativeHelper = Substitute.For<INativeHelper>();
        nativeHelper.DistributionChannel.Returns("direct");

        using var service = new ActivityTelemetryService(
            server,
            state,
            nativeHelper,
            NullLogger<ActivityTelemetryService>.Instance);
        await service.InitializeAsync(CancellationToken.None);

        using var source = new ActivitySource("Everywhere.Tests.ModelSession");
        using var first = source.StartActivity("gen_ai.invoke_agent");
        await WaitForCountAsync(server.Requests, 1);
        await Task.Delay(50);

        using var second = source.StartActivity("gen_ai.invoke_agent");
        await Task.Delay(50);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(server.Requests, Has.Count.EqualTo(1));
            Assert.That(state.TelemetryLastEngagedDate, Is.Null);
        }
    }

    [Test]
    public async Task InvokeAgentActivity_WhenActivityTelemetryDisabled_SuppressesAndResumesRequests()
    {
        Telemetry.IsActivityDataEnabled = false;
        var state = new PersistentState(new InMemoryKeyValueStorage());
        using var server = new RecordingTelemetryHttpFactory(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var nativeHelper = Substitute.For<INativeHelper>();
        nativeHelper.DistributionChannel.Returns("direct");

        using var service = new ActivityTelemetryService(
            server,
            state,
            nativeHelper,
            NullLogger<ActivityTelemetryService>.Instance);
        await service.InitializeAsync(CancellationToken.None);

        using var source = new ActivitySource("Everywhere.Tests.ModelSession");
        using var suppressed = source.StartActivity("gen_ai.invoke_agent");
        await Task.Delay(50);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(server.Requests, Is.Empty);
            Assert.That(state.TelemetryLastEngagedDate, Is.Null);
        }

        Telemetry.IsActivityDataEnabled = true;
        using var resumed = source.StartActivity("gen_ai.invoke_agent");
        await WaitForCountAsync(server.Requests, 1);
        await WaitForConditionAsync(() => state.TelemetryLastEngagedDate is not null);

        Assert.That(server.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task InvokeAgentActivity_WhenSharingTurnsOffDuringClientCreation_SkipsPingUntilNextEnabledEvent()
    {
        var state = new PersistentState(new InMemoryKeyValueStorage());
        using var server = new RecordingTelemetryHttpFactory(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(ActivityTelemetryService.HttpClientName).Returns(_ =>
        {
            if (server.CreateClientCount == 0) Telemetry.IsActivityDataEnabled = false;
            return server.CreateClient(ActivityTelemetryService.HttpClientName);
        });
        using var service = new ActivityTelemetryService(
            factory, state, Substitute.For<INativeHelper>(), NullLogger<ActivityTelemetryService>.Instance);
        await service.InitializeAsync(CancellationToken.None);

        using var source = new ActivitySource("Everywhere.Tests.ModelSession");
        using var skipped = source.StartActivity("gen_ai.invoke_agent");
        Assert.That(server.CreateClientCount, Is.EqualTo(1));
        Assert.That(server.Requests, Is.Empty);
        Assert.That(state.TelemetryLastEngagedDate, Is.Null);

        Telemetry.IsActivityDataEnabled = true;
        using var resumed = source.StartActivity("gen_ai.invoke_agent");
        await WaitForConditionAsync(() => state.TelemetryLastEngagedDate is not null);
        Assert.That(server.Requests, Has.Count.EqualTo(1));
        Assert.That(state.TelemetryLastEngagedDate, Is.Not.Null);
    }

    [Test, Explicit("Select this test by name and append: -- RunConfiguration.EnvironmentVariables.DO_NOT_TRACK=1")]
    public async Task InvokeAgentActivity_WhenProcessOptsOut_SuppressesPingDespiteEnabledSetting()
    {
        Assert.That(Environment.GetEnvironmentVariable(Telemetry.DoNotTrackEnvironmentVariable), Is.EqualTo("1"));
        var state = new PersistentState(new InMemoryKeyValueStorage());
        using var server = new RecordingTelemetryHttpFactory(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var service = new ActivityTelemetryService(
            server, state, Substitute.For<INativeHelper>(), NullLogger<ActivityTelemetryService>.Instance);
        await service.InitializeAsync(CancellationToken.None);

        using var source = new ActivitySource("Everywhere.Tests.ModelSession");
        using var activity = source.StartActivity("gen_ai.invoke_agent");
        Assert.That(Telemetry.IsActivityDataEnabled, Is.True);
        Assert.That(server.CreateClientCount, Is.Zero);
        Assert.That(state.TelemetryLastEngagedDate, Is.Null);
    }

    [Test]
    public async Task InvokeAgentActivity_WhenAlreadyReportedTodayForCurrentVersion_SuppressesRequests()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
        var state = new PersistentState(new InMemoryKeyValueStorage())
        {
            TelemetryFirstSeenDate = today,
            TelemetryLastEngagedDate = $"{today}|{RuntimeConstants.Version}"
        };
        using var server = new RecordingTelemetryHttpFactory(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var nativeHelper = Substitute.For<INativeHelper>();
        nativeHelper.DistributionChannel.Returns("direct");

        using var service = new ActivityTelemetryService(
            server,
            state,
            nativeHelper,
            NullLogger<ActivityTelemetryService>.Instance);
        await service.InitializeAsync(CancellationToken.None);

        using var source = new ActivitySource("Everywhere.Tests.ModelSession");
        using var activity = source.StartActivity("gen_ai.invoke_agent");
        await Task.Delay(50);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(server.CreateClientCount, Is.EqualTo(0));
            Assert.That(server.Requests, Is.Empty);
        }
    }

    private static async Task WaitForCountAsync<T>(IReadOnlyCollection<T> collection, int expectedCount)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (collection.Count < expectedCount && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }

    private static async Task WaitForConditionAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }

    private sealed record RecordedRequest(Uri Uri, bool HasAuthorization, string Body);

    private sealed class RecordingTelemetryHttpFactory(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        string? baseAddress = "https://cloud.example.invalid/")
        : IHttpClientFactory, IDisposable
    {
        private readonly RecordingHandler _handler = new(responder);
        private int _createClientCount;

        public int CreateClientCount => Volatile.Read(ref _createClientCount);

        public ConcurrentQueue<RecordedRequest> Requests => _handler.Requests;

        public HttpClient CreateClient(string name)
        {
            Assert.That(name, Is.EqualTo(ActivityTelemetryService.HttpClientName));
            Interlocked.Increment(ref _createClientCount);
            return new HttpClient(_handler, disposeHandler: false)
            {
                BaseAddress = baseAddress is null ? null : new Uri(baseAddress)
            };
        }

        public void Dispose() => _handler.Dispose();

        private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
        {
            public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content is null
                    ? string.Empty
                    : await request.Content.ReadAsStringAsync(cancellationToken);
                Requests.Enqueue(new RecordedRequest(request.RequestUri!, request.Headers.Authorization is not null, body));
                return responder(request);
            }
        }
    }
}
