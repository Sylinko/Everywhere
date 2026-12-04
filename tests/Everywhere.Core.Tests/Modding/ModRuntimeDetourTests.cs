using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Everywhere.Core.Tests.Modding.Fixtures;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Hosting.Installation;
using Everywhere.Modding.Hosting.Loading;
using Everywhere.Modding.Hosting.Services;
using Everywhere.Modding.Packaging;
using Microsoft.Extensions.DependencyInjection;
using MonoMod.RuntimeDetour;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Verifies that <see cref="MonoMod.RuntimeDetour"/> is exported by <c>Everywhere.Core</c>,
/// loads in the host <see cref="AssemblyLoadContext.Default"/>, and cleanly reverts detours
/// so collectible mod assemblies unload on .NET 11.
/// </summary>
[NonParallelizable]
public sealed class ModRuntimeDetourTests
{
    private string _rootDirectory = "";

    /// <summary>
    /// Host-owned target method intercepted by collectible mod fixtures.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static string TargetMethod(string value) => value + ":base";

    /// <summary>
    /// Allocates an isolated temporary workspace for each test run.
    /// </summary>
    [SetUp]
    public void SetUp()
    {
        _rootDirectory = Path.Combine(
            Path.GetTempPath(),
            "Everywhere.ModRuntimeDetour.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_rootDirectory);
    }

    /// <summary>
    /// Removes temporary mod files after unloading has completed.
    /// </summary>
    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_rootDirectory))
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
    }

    /// <summary>
    /// Confirms <see cref="MonoMod.RuntimeDetour"/> and its runtime dependencies come from the host
    /// in the non-collectible default load context.
    /// </summary>
    [Test]
    public void HostDependencies_EverywhereCore_ExportsMonoModRuntimeDetourInDefaultLoadContext()
    {
        Assert.That(
            AssemblyLoadContext.GetLoadContext(typeof(Hook).Assembly),
            Is.SameAs(AssemblyLoadContext.Default));

        var depsPath = Path.Combine(AppContext.BaseDirectory, "Everywhere.Core.Tests.deps.json");
        Assert.That(File.Exists(depsPath), Is.True, $"Missing dependency manifest at '{depsPath}'.");

        using var document = JsonDocument.Parse(File.ReadAllText(depsPath));
        var targets = document.RootElement.GetProperty("targets");
        var runtimeTargetName = document.RootElement.GetProperty("runtimeTarget").GetProperty("name").GetString();
        Assert.That(runtimeTargetName, Is.Not.Null.And.Not.Empty);

        var selectedTarget = targets.GetProperty(runtimeTargetName!);
        var coreEntry = selectedTarget.EnumerateObject()
            .Single(property => property.Name.StartsWith("Everywhere.Core/", StringComparison.OrdinalIgnoreCase));
        var coreDependencies = coreEntry.Value.GetProperty("dependencies");

        Assert.That(coreDependencies.TryGetProperty("MonoMod.RuntimeDetour", out _), Is.True);

        string[] expectedAssemblies =
        [
            "MonoMod.RuntimeDetour.dll",
            "MonoMod.Core.dll",
            "MonoMod.Utils.dll",
            "MonoMod.Backports.dll",
            "MonoMod.ILHelpers.dll"
        ];
        foreach (var assemblyFile in expectedAssemblies)
        {
            var assemblyPath = Path.Combine(AppContext.BaseDirectory, assemblyFile);
            Assert.That(File.Exists(assemblyPath), Is.True, $"Missing host MonoMod assembly '{assemblyPath}'.");
        }
    }

    /// <summary>
    /// Loads a collectible mod without bundled MonoMod DLLs, applies a <see cref="Hook"/> via the host,
    /// then unloads and verifies the target method is restored and the collectible load context collects.
    /// </summary>
    [Test]
    public async Task ApplyAsync_CollectibleModInstallsAndDisposesRuntimeDetourHook_RestoresTargetAndCollects()
    {
        var services = CreateHostServiceContainer();
        await using var serviceScope = services;
        var engine = CreateModEngine(services);
        var definition = CreateCollectibleDefinition("acme.detour", typeof(CollectibleDetourMod));

        Assert.That(TargetMethod("item"), Is.EqualTo("item:base"));

        var activated = await engine.ApplyAsync([definition]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(activated.Status, Is.EqualTo(ModApplyStatus.Applied), Describe(activated));
            Assert.That(TargetMethod("item"), Is.EqualTo("item:base:hooked"));
        }

        var stopped = await engine.ApplyAsync([]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopped.Status, Is.EqualTo(ModApplyStatus.Applied), Describe(stopped));
            Assert.That(stopped.ResidentAssemblyNames, Is.Empty);
            Assert.That(TargetMethod("item"), Is.EqualTo("item:base"));
        }
    }

    /// <summary>
    /// Verifies that when a collectible mod throws after registering a <see cref="Hook"/>,
    /// <see cref="ModEngine"/> rolls back the detour and releases the collectible load context.
    /// </summary>
    [Test]
    public async Task ApplyAsync_CollectibleModThrowsAfterInstallingRuntimeDetourHook_RollsBackHookAndCollects()
    {
        var services = CreateHostServiceContainer();
        await using var serviceScope = services;
        var engine = CreateModEngine(services);
        var definition = CreateCollectibleDefinition("acme.detour.failing", typeof(CollectibleFailingDetourMod));

        Assert.That(TargetMethod("item"), Is.EqualTo("item:base"));

        var result = await engine.ApplyAsync([definition]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ModApplyStatus.CompletedWithErrors), Describe(result));
            Assert.That(result.ResidentAssemblyNames, Is.Empty);
            Assert.That(Describe(result), Does.Contain("Simulated detour initialization failure"));
            Assert.That(engine.Mods.Single().State, Is.EqualTo(ModState.Failed));
            Assert.That(TargetMethod("item"), Is.EqualTo("item:base"));
        }
    }

    private static HostServiceContainer CreateHostServiceContainer()
    {
        var targetMethod = typeof(ModRuntimeDetourTests).GetMethod(
                nameof(TargetMethod),
                BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("TargetMethod could not be resolved.");

        var collection = new ServiceCollection()
            .AddSingleton<Func<MethodInfo>>(() => targetMethod);
        return new HostServiceContainer(collection);
    }

    private static ModEngine CreateModEngine(HostServiceContainer services)
    {
        var selfLocation = typeof(ModRuntimeDetourTests).Assembly.Location;
        var hostPaths = Directory.GetFiles(AppContext.BaseDirectory, "*.dll")
            .Append(typeof(Porta.Pty.IPtyConnection).Assembly.Location)
            .Where(path => !string.Equals(path, selfLocation, StringComparison.OrdinalIgnoreCase) && IsManagedAssembly(path))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        return new ModEngine(
            new HostAssemblyCatalog(hostPaths),
            services,
            new ModEngineOptions
            {
                CallbackTimeout = TimeSpan.FromMilliseconds(500),
                CollectionAttempts = 20,
                CollectionDelay = TimeSpan.FromMilliseconds(25)
            });
    }

    private ModDefinition CreateCollectibleDefinition(string modId, Type entryType)
    {
        var modDirectory = Path.Combine(_rootDirectory, modId);
        Directory.CreateDirectory(modDirectory);

        var sourceAssemblyPath = typeof(ModRuntimeDetourTests).Assembly.Location;
        var assemblyFileName = Path.GetFileName(sourceAssemblyPath);
        File.Copy(sourceAssemblyPath, Path.Combine(modDirectory, assemblyFileName), overwrite: true);

        var manifest = new ModManifest
        {
            Id = modId,
            Version = "1.0.0",
            Entry = new UniversalModEntry
            {
                Assembly = assemblyFileName,
                Type = entryType.FullName ?? throw new InvalidOperationException("Missing entry type full name."),
                Framework = "net11.0",
                ModApiVersion = "[1.0,2.0)",
                Assemblies = [assemblyFileName]
            }
        };

        return new ModDefinition(
            new ModInstallation
            {
                InstallationId = modId,
                Directory = modDirectory,
                Manifest = manifest
            },
            Path.Combine(_rootDirectory, "data", modId),
            "win-x64",
            "1.0.0",
            "1.0.0",
            "net11.0");
    }

    private static string Describe(ModApplyResult result) =>
        string.Join(Environment.NewLine, result.Diagnostics.Select(item => item.Code + ": " + item.Detail));

    private static bool IsManagedAssembly(string path)
    {
        try
        {
            AssemblyName.GetAssemblyName(path);
            return true;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }
}
