using System.Reflection;
using System.Runtime.CompilerServices;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Hosting.Installation;
using Everywhere.Modding.Hosting.Loading;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Hosting.Services;
using Everywhere.Modding.Packaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Everywhere.Modding.Tests;

/// <summary>
/// Verifies collectible ALC exception attribution without retention, boot-guard persistence, and bounded operation log rotation.
/// </summary>
public sealed class ModSafetyTests
{
    private string _tempDirectory = string.Empty;
    private readonly List<HostServiceContainer> _containers = [];

    [SetUp]
    public void SetUp()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "Everywhere.ModSafety.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
    }

    [TearDown]
    public async Task TearDown()
    {
        foreach (var container in _containers)
        {
            await container.DisposeAsync();
        }

        _containers.Clear();
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    [Test]
    public async Task TryAttributeException_WhenThrownFromCollectibleMod_ReturnsModIdAndAllowsUnload()
    {
        string? directModId = null;
        string? wrappedModId = null;
        var hasAttributedDirect = false;
        var hasAttributedWrapped = false;
        var hasAttributedHost = false;

        var engine = CreateEngine(
            out var inspectCallbackSetter,
            out var modIdHolder);
        inspectCallbackSetter((modEngine, services, entryType) =>
        {
            var directException = CaptureModException(entryType);
            if (directException is null)
            {
                Assert.Fail("Expected fixture invocation to throw.");
                return;
            }

            hasAttributedDirect = modEngine.TryAttributeException(directException, out directModId);

            var wrapped = new AggregateException("wrapped", new TargetInvocationException(directException));
            hasAttributedWrapped = modEngine.TryAttributeException(wrapped, out wrappedModId);

            hasAttributedHost = modEngine.TryAttributeException(new InvalidOperationException("host error"), out _);
            _ = services;
        });

        modIdHolder();
        Assert.That((await engine.ApplyAsync([CreateDefinition("B")])).Status, Is.EqualTo(ModApplyStatus.Applied));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hasAttributedDirect, Is.True);
            Assert.That(directModId, Is.EqualTo("fixture.b"));
            Assert.That(hasAttributedWrapped, Is.True);
            Assert.That(wrappedModId, Is.EqualTo("fixture.b"));
            Assert.That(hasAttributedHost, Is.False);
        }

        // Attributing exceptions must never pin the collectible ALC across hot unload.
        var unloadResult = await engine.ApplyAsync([]);
        Assert.That(unloadResult.Status, Is.EqualTo(ModApplyStatus.Applied));
        Assert.That(unloadResult.ResidentAssemblyNames, Is.Empty);
        await engine.DisposeAsync();
    }

    [Test]
    public void ModBootGuard_BeginRecordFaultAndSettle_PreservesFatalBlameAgainstMarkSucceeded()
    {
        var guardPath = Path.Combine(_tempDirectory, ModBootGuard.DefaultFileName);
        var guard = new ModBootGuard(guardPath);

        Assert.That(guard.TryRead(), Is.Null);

        guard.BeginBoot("run-1", ["acme.b", "acme.a"], previousUncleanBoots: 1);
        var active = guard.TryRead();
        if (active is null)
        {
            Assert.Fail("Expected active boot guard document.");
            return;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(active.IsActive, Is.True);
            Assert.That(active.CandidateModIds, Is.EqualTo(new[] { "acme.a", "acme.b" }));
            Assert.That(active.ConsecutiveUncleanBoots, Is.EqualTo(2));
            Assert.That(active.BlamedModId, Is.Null);
        }

        guard.MarkBootSucceeded();
        Assert.That(File.Exists(guardPath), Is.False);

        // Fatal faults recorded after stabilization (e.g., during runtime) must survive normal shutdown cleanup.
        guard.RecordFatalFault("run-1", "acme.bad", "System.InvalidOperationException:\nboom\r\nat Mod.Run()");
        guard.MarkBootSucceeded();

        var blamed = guard.TryRead();
        if (blamed is null)
        {
            Assert.Fail("Expected blamed boot guard document.");
            return;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blamed.IsActive, Is.True);
            Assert.That(blamed.BlamedModId, Is.EqualTo("acme.bad"));
            Assert.That(blamed.BlamedErrorSummary, Is.EqualTo("System.InvalidOperationException: boom at Mod.Run()"));
        }

        guard.Clear();
        Assert.That(File.Exists(guardPath), Is.False);
    }

    [Test]
    public void ModOperationLog_AppendAndRotate_BoundsSegmentsAndSkipsMalformedLines()
    {
        var logPath = Path.Combine(_tempDirectory, ModOperationLog.DefaultFileName);
        var log = new ModOperationLog(logPath, maxSegmentBytes: 256);

        for (var i = 0; i < 8; i++)
        {
            log.Append($"run-{i}", "install", "applied", $"acme.mod{i}", new string('x', 80));
        }

        Assert.That(File.Exists(log.ArchiveFilePath), Is.True);
        File.AppendAllText(log.FilePath, "{corrupt-partial-line\n");
        log.Append("run-tail", "ui-fault", "fault", "acme.bad", new string('y', 2000));

        var recent = log.ReadRecent(10);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recent.Count, Is.GreaterThanOrEqualTo(2));
            Assert.That(recent[^1].Action, Is.EqualTo("ui-fault"));
            Assert.That(recent[^1].ModId, Is.EqualTo("acme.bad"));
            Assert.That(recent[^1].Detail, Has.Length.EqualTo(ModOperationLog.MaxDetailLength));
        }

        var bounded = log.ReadRecent(2);
        Assert.That(bounded, Has.Count.EqualTo(2));
        Assert.That(bounded[^1].RunId, Is.EqualTo("run-tail"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Exception? CaptureModException(Type entryType)
    {
        try
        {
            var instance = Activator.CreateInstance(entryType)
                ?? throw new InvalidOperationException("Failed to instantiate fixture entry.");
            var method = entryType.GetMethod(nameof(IMod.InitializeAsync))
                ?? throw new MissingMethodException(entryType.FullName, nameof(IMod.InitializeAsync));
            var taskObj = method.Invoke(instance, [null, CancellationToken.None])
                ?? throw new InvalidOperationException("InitializeAsync returned null.");
            ((ValueTask)taskObj).AsTask().GetAwaiter().GetResult();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private ModEngine CreateEngine(
        out Action<Action<ModEngine, IServiceProvider, Type>> setInspectCallback,
        out Action attachEngineReference
    )
    {
        var holder = new EngineHolder();
        Action<ModEngine, IServiceProvider, Type>? callback = null;

        var registrations = new ServiceCollection();
        registrations.AddSingleton<Action<string>>(_ => { });
        registrations.AddSingleton<Action<IServiceProvider, Type>>((services, entryType) =>
        {
            if (holder.Engine is { } activeEngine)
            {
                callback?.Invoke(activeEngine, services, entryType);
            }
        });

        var container = new HostServiceContainer(registrations);
        _containers.Add(container);
        var engine = new ModEngine(
            new HostAssemblyCatalog([typeof(ILogger<>).Assembly.Location]),
            container,
            new ModEngineOptions
            {
                CallbackTimeout = TimeSpan.FromMilliseconds(300),
                CollectionAttempts = 12,
                CollectionDelay = TimeSpan.FromMilliseconds(10)
            });
        holder.Engine = engine;

        setInspectCallback = cb => callback = cb;
        attachEngineReference = () => _ = engine;
        return engine;
    }

    private sealed class EngineHolder
    {
        public ModEngine? Engine { get; set; }
    }

    private ModDefinition CreateDefinition(string suffix)
    {
        var assembly = $"ModFixture.{suffix}.dll";
        var id = "fixture." + suffix.ToLowerInvariant();
        var manifest = new ModManifest
        {
            Id = id,
            Version = "1.0.0",
            Entry = new UniversalModEntry
            {
                Assembly = assembly,
                Type = "ModFixture.Entry",
                Framework = "net11.0",
                ModApiVersion = "[1.0,2.0)",
                Assemblies = [assembly]
            }
        };

        return new ModDefinition(
            new ModInstallation
            {
                InstallationId = suffix,
                Directory = Path.Combine(TestContext.CurrentContext.TestDirectory, "fixtures"),
                Manifest = manifest
            },
            Path.Combine(_tempDirectory, "data", id),
            "win-x64",
            "1.0.0",
            "1.0.0",
            "net11.0");
    }
}
