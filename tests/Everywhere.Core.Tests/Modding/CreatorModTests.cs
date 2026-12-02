using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using Avalonia.Headless.NUnit;
using Avalonia.Svg.Skia;
using Avalonia.Threading;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.Modding;
using Everywhere.Modding.DevHost;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Hosting.Installation;
using Everywhere.Modding.Hosting.Loading;
using Everywhere.Modding.Hosting.Services;
using Everywhere.Modding.Packaging;
using Everywhere.Modding.Toolchain;
using Everywhere.Views;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Tabler.Avalonia;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Exercises the packaged <c>everywhere.creator</c> built-in opt-in mod inside a real collectible
/// <see cref="ModEngine"/>, verifying its three tools, consent hooks, Main/DevHost dispatch, built-in index metadata,
/// and clean collectible hot unload.
/// </summary>
[NonParallelizable]
public sealed class CreatorModTests
{
    [AvaloniaTest]
    public async Task PackagedCreator_LoadsRegistersThreeToolsEnforcesConsentAndUnloadsCleanly()
    {
        await using var harness = await CreatorHarness.CreateAsync();

        Assert.That(typeof(Entrance).Assembly.GetType("Everywhere.Chat.Plugins.BuiltIn.ModDevelopmentPlugin"), Is.Null);

        var applied = await harness.Engine.ApplyAsync([harness.CreatorDefinition]);
        Assert.That(applied.Status, Is.EqualTo(ModApplyStatus.Applied), Describe(applied));

        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Assert.That(harness.PluginManager.NativePlugins.Any(static p => p.Key == "mod.creator"), Is.True);

        AssertCreatorIconLoaded(harness.PluginManager);

        await ExerciseCreatorToolsAsync(harness);

        var unloaded = await harness.Engine.ApplyAsync([]);
        Assert.That(unloaded.Status, Is.EqualTo(ModApplyStatus.Applied), Describe(unloaded));
        Assert.That(unloaded.ResidentAssemblyNames, Is.Empty);

        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Assert.That(harness.PluginManager.NativePlugins, Is.Empty);
    }

    [Test]
    [Platform("Win")]
    public void BuiltInEmbeddedIndex_ExposesCreatorAsDevelopmentCategoryAndDisabledByDefault()
    {
        var repoRoot = FindRepositoryRoot();
        var configuration = DetectBuildConfiguration();
        var hostDll = LocateSingleFile(
            Path.Combine(repoRoot, "src", "Everywhere.Windows", "bin", configuration),
            "Everywhere.dll");
        if (hostDll is null)
        {
            Assert.Fail("Everywhere.Windows must be built before inspecting embedded built-in mod index.");
            return;
        }

        var alc = new AssemblyLoadContext("BuiltInIndexProbe", isCollectible: true);
        try
        {
            var assembly = alc.LoadFromAssemblyPath(hostDll);
            using var stream = assembly.GetManifestResourceStream("Everywhere.BuiltInMods/index.json");
            Assert.That(stream, Is.Not.Null, "Embedded built-in index.json resource was not found.");
            if (stream is null) return;

            var index = ModIndexFile.Read(stream);
            var creator = index.Mods.SingleOrDefault(static m => m.Id == "everywhere.creator");
            Assert.That(creator, Is.Not.Null);
            if (creator is null) return;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(creator.IsDefaultEnabled, Is.False);
                Assert.That(creator.Metadata.Category, Is.EqualTo("development"));
                Assert.That(creator.Versions, Is.Not.Empty);
            }
        }
        finally
        {
            alc.Unload();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AssertCreatorIconLoaded(IChatPluginManager pluginManager)
    {
        var plugin = pluginManager.NativePlugins.Single(static p => p.Key == "mod.creator");
        Assert.That(plugin.BeautifulIcon, Is.InstanceOf<ChatPluginBeautifulIcon.EncodedImage>());
        if (plugin.BeautifulIcon is ChatPluginBeautifulIcon.EncodedImage encoded)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(encoded.Format, Is.EqualTo(ChatPluginImageFormat.Svg));
                Assert.That(encoded.Data.IsEmpty, Is.False);
            }

            Assert.That(
                PluginIconImageLoader.TryDecodeEncodedImage(encoded.Data, encoded.Format, out var image, out var ownedResource),
                Is.True);
            using (ownedResource)
            {
                Assert.That(image, Is.InstanceOf<SvgImage>());
                if (image is SvgImage svgImage)
                {
                    Assert.That(svgImage.Source?.Picture, Is.Not.Null);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ExerciseCreatorToolsAsync(CreatorHarness harness)
    {
        await using var chat = new RootChatContext(new ChatData(), null);
        var scope = await harness.PluginManager.CreateScopeAsync(
            new AdvancedAssistantConfiguration(),
            chat,
            chat.Data.RootNode,
            null,
            CancellationToken.None);

        var functions = scope.Plugins
            .SelectMany(static p => p.Functions)
            .ToDictionary(static f => f.Name, StringComparer.Ordinal);

        Assert.That(scope.TryGetBinding("mod__prepare_mod_dev_env", out var prepareBinding, out _), Is.True);
        Assert.That(scope.TryGetBinding("mod__manage_mod_dev_host", out var devHostBinding, out _), Is.True);
        Assert.That(scope.TryGetBinding("mod__manage_mod", out var manageModBinding, out _), Is.True);
        if (prepareBinding is null || devHostBinding is null || manageModBinding is null) return;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                functions.Keys,
                Is.EquivalentTo(["prepare_mod_dev_env", "manage_mod_dev_host", "manage_mod"]));
            Assert.That(functions["prepare_mod_dev_env"].Permissions, Is.EqualTo(ChatFunctionPermissions.ProcessAccess));
            Assert.That(functions["prepare_mod_dev_env"].CanBypassApproval, Is.True);
            Assert.That(functions["manage_mod_dev_host"].Permissions, Is.EqualTo(ChatFunctionPermissions.FullAccess));
            Assert.That(functions["manage_mod_dev_host"].CanBypassApproval, Is.False);
            Assert.That(functions["manage_mod"].Permissions, Is.EqualTo(ChatFunctionPermissions.FullAccess));
            Assert.That(functions["manage_mod"].CanBypassApproval, Is.False);
        }

        await AssertConsentDecisionAsync(chat, devHostBinding, new Dictionary<string, object?> { ["action"] = "Status" }, true);
        await AssertConsentDecisionAsync(chat, devHostBinding, new Dictionary<string, object?> { ["action"] = "Launch" }, null);
        await AssertConsentDecisionAsync(chat, devHostBinding, new Dictionary<string, object?> { ["action"] = "Stop" }, null);
        await AssertConsentDecisionAsync(chat, manageModBinding, new Dictionary<string, object?> { ["action"] = "List", ["target"] = "DevHost" }, true);
        await AssertConsentDecisionAsync(chat, manageModBinding, new Dictionary<string, object?> { ["action"] = "List", ["target"] = "Main" }, true);
        await AssertConsentDecisionAsync(chat, manageModBinding, new Dictionary<string, object?> { ["action"] = "ImportOrReload", ["target"] = "Main", ["path"] = "demo.zip" }, null);
        await AssertConsentDecisionAsync(chat, manageModBinding, new Dictionary<string, object?> { ["action"] = "Uninstall", ["target"] = "DevHost", ["modId"] = "demo.mod" }, null);

        var mainPreview = manageModBinding.Function.BeforeCallHook?.Invoke(
            new FunctionCallContent(
                "preview-main",
                manageModBinding.Declaration.Name,
                new Dictionary<string, object?> { ["action"] = "ImportOrReload", ["target"] = "Main", ["path"] = "demo.zip" }));
        var devHostPreview = manageModBinding.Function.BeforeCallHook?.Invoke(
            new FunctionCallContent(
                "preview-devhost",
                manageModBinding.Declaration.Name,
                new Dictionary<string, object?> { ["action"] = "Enable", ["target"] = "DevHost", ["sessionId"] = "s1", ["modId"] = "a.b", ["shouldCascade"] = true }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mainPreview?.ReadLiveOutput(), Does.Contain("[Main]").And.Contain("ImportOrReload").And.Contain("demo.zip"));
            Assert.That(devHostPreview?.ReadLiveOutput(), Does.Contain("[DevHost: s1]").And.Contain("Enable").And.Contain("a.b").And.Contain("[cascade]"));
        }

        // prepare_mod_dev_env(shouldEnsureSdk: false) succeeds cleanly without network calls.
        var envResult = await prepareBinding.InvokeAsync(
            harness.Services,
            new FunctionCallContent(
                "call-env",
                prepareBinding.Declaration.Name,
                new Dictionary<string, object?> { ["shouldEnsureSdk"] = false }),
            CancellationToken.None);
        Assert.That(envResult.Result?.ToString(), Does.Contain("mod-host.json").And.Contain("mod-dev-host"));

        // manage_mod_dev_host(Status) handles 0, 1, and 2 sessions without throwing.
        harness.DevHostService.Sessions.Returns([]);
        var emptyStatus = await devHostBinding.InvokeAsync(
            harness.Services,
            new FunctionCallContent(
                "call-status-0",
                devHostBinding.Declaration.Name,
                new Dictionary<string, object?> { ["action"] = "Status" }),
            CancellationToken.None);
        Assert.That(emptyStatus.Result?.ToString(), Does.Contain("\"activeSessions\": []"));

        var sessionA = Substitute.For<IModDevHostSession>();
        sessionA.SessionId.Returns("alpha");
        sessionA.ProcessId.Returns(101);
        sessionA.IsHeadless.Returns(true);
        sessionA.ProfileDirectory.Returns("/profile-a");
        sessionA.LogFilePath.Returns("/host-a.log");
        sessionA.ProcessLogPath.Returns("/proc-a.log");
        sessionA.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(
            new ModDevHostStatus("alpha", 101, true, true, false, "/profile-a", "/host-a.log", "/proc-a.log", ModLaunchMode.Normal, [], []));
        harness.DevHostService.Sessions.Returns([sessionA]);

        var singleStatus = await devHostBinding.InvokeAsync(
            harness.Services,
            new FunctionCallContent(
                "call-status-1",
                devHostBinding.Declaration.Name,
                new Dictionary<string, object?> { ["action"] = "Status" }),
            CancellationToken.None);
        Assert.That(singleStatus.Result?.ToString(), Does.Contain("\"sessionId\": \"alpha\""));

        // manage_mod(DevHost) defaults to sole session and throws clearly on 0 or >1 sessions.
        sessionA.SetModEnabledAsync("sample.mod", true, false, Arg.Any<CancellationToken>()).Returns(
            new ModDevHostOperationOutcome(true, ModOperationStatus.Applied, "Enabled", []));
        var enableDevResult = await manageModBinding.InvokeAsync(
            harness.Services,
            new FunctionCallContent(
                "call-dev-enable",
                manageModBinding.Declaration.Name,
                new Dictionary<string, object?> { ["action"] = "Enable", ["target"] = "DevHost", ["modId"] = "sample.mod" }),
            CancellationToken.None);
        Assert.That(enableDevResult.Result?.ToString(), Does.Contain("\"target\": \"DevHost\"").And.Contain("\"sessionId\": \"alpha\""));

        var sessionB = Substitute.For<IModDevHostSession>();
        sessionB.SessionId.Returns("beta");
        sessionB.ProcessId.Returns(202);
        harness.DevHostService.Sessions.Returns([sessionA, sessionB]);

        var multiStatus = await devHostBinding.InvokeAsync(
            harness.Services,
            new FunctionCallContent(
                "call-status-2",
                devHostBinding.Declaration.Name,
                new Dictionary<string, object?> { ["action"] = "Status" }),
            CancellationToken.None);
        Assert.That(multiStatus.Result?.ToString(), Does.Contain("\"alpha\"").And.Contain("\"beta\""));

        var ambiguousError = await Assert.ThrowsAsync<HandledFunctionInvokingException>(() => manageModBinding.InvokeAsync(
            harness.Services,
            new FunctionCallContent(
                "call-dev-ambiguous",
                manageModBinding.Declaration.Name,
                new Dictionary<string, object?> { ["action"] = "List", ["target"] = "DevHost" }),
            CancellationToken.None));
        Assert.That(ambiguousError?.SubExceptionType, Is.EqualTo(HandledFunctionInvokingExceptionType.ArgumentError));

        // manage_mod(Main) routes directly to IModManager.
        harness.ModManager.SetEnabledAsync("sample.mod", true, false, false, Arg.Any<CancellationToken>())
            .Returns(new ModOperationResult { Status = ModOperationStatus.Applied, Message = "Main enabled" });
        var mainEnableResult = await manageModBinding.InvokeAsync(
            harness.Services,
            new FunctionCallContent(
                "call-main-enable",
                manageModBinding.Declaration.Name,
                new Dictionary<string, object?> { ["action"] = "Enable", ["target"] = "Main", ["modId"] = "sample.mod" }),
            CancellationToken.None);
        Assert.That(mainEnableResult.Result?.ToString(), Does.Contain("\"target\": \"Main\"").And.Contain("\"isSuccess\": true"));
        await harness.ModManager.Received(1).SetEnabledAsync("sample.mod", true, false, false, Arg.Any<CancellationToken>());
    }

    private static async Task AssertConsentDecisionAsync(
        RootChatContext chat,
        ToolBinding binding,
        IDictionary<string, object?> arguments,
        bool? expectedDecision
    )
    {
        var call = new FunctionCallContent("consent-" + Guid.NewGuid().ToString("N"), binding.Declaration.Name, arguments);
        var session = Substitute.For<ModelSession>(
            new AdvancedAssistantConfiguration(),
            new ModelConnection(ModelProviderSchema.OpenAI, "https://example.invalid", null, new HttpClient(), null));
        await using var generationServices = new ServiceCollection().BuildServiceProvider();
        await using var generation = new GenerationContext(
            generationServices,
            session,
            null,
            Substitute.For<IPromptRenderer>(),
            "constraints",
            Modalities.Text,
            80,
            -1,
            new GenerationApprovalState(ToolApprovalMode.Ask),
            true,
            chat.Data.RootNode);
        var reviewer = Substitute.For<IToolApprovalReviewer>();
        await using var context = new FunctionCallContext(
            generation.Services,
            chat,
            binding,
            new FunctionCallChatMessage(TablerIconKind.Sparkles, new DirectLocaleKey("creator")),
            call,
            new ObservableToolRulesets(),
            generation,
            reviewer);
        var request = new PermissionConsentRequest(binding.Function);
        var decision = binding.Function.PermissionConsentHook?.Invoke(context, request);
        Assert.That(decision, Is.EqualTo(expectedDecision));
    }

    private static string Describe(ModApplyResult result) =>
        string.Join("; ", result.Diagnostics.Select(static diagnostic => $"{diagnostic.Code}:{diagnostic.Detail}"));

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "global.json")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Could not locate repository root.");
    }

    private static string DetectBuildConfiguration()
    {
#if DEBUG
        return "Debug";
#else
        return "Release";
#endif
    }

    private static string? LocateSingleFile(string rootDirectory, string searchPattern)
    {
        if (!Directory.Exists(rootDirectory))
        {
            return null;
        }

        return Directory.EnumerateFiles(rootDirectory, searchPattern, SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private sealed class CreatorHarness : IAsyncDisposable
    {
        public ModEngine Engine { get; }
        public ModDefinition CreatorDefinition { get; }
        public ChatPluginManager PluginManager { get; }
        public IModDevHostService DevHostService { get; }
        public IModManager ModManager { get; }
        public IServiceProvider Services => _services;

        private readonly string _root;
        private readonly HostServiceContainer _services;

        private CreatorHarness(
            string root,
            HostServiceContainer services,
            ChatPluginManager pluginManager,
            IModDevHostService devHostService,
            IModManager modManager,
            ModEngine engine,
            ModDefinition creatorDefinition
        )
        {
            _root = root;
            _services = services;
            PluginManager = pluginManager;
            DevHostService = devHostService;
            ModManager = modManager;
            Engine = engine;
            CreatorDefinition = creatorDefinition;
        }

        public static async Task<CreatorHarness> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "Everywhere.Creator.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);

            var packagePath = Path.Combine(AppContext.BaseDirectory, "creator-mod", "everywhere.creator.zip");
            Assert.That(File.Exists(packagePath), Is.True, $"Missing packaged creator mod at '{packagePath}'.");

            var store = new ModPackageStore(
                Path.Combine(root, "installed"),
                Path.Combine(root, "data"),
                Path.Combine(root, "staging"));

            ModInstallation installation;
            await using (var archive = File.OpenRead(packagePath))
            {
                installation = await store.ImportAsync(archive);
            }

            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(installation.Directory, "mod.json")));
            Assert.That(json.RootElement.GetProperty("id").GetString(), Is.EqualTo("everywhere.creator"));

            var httpFactory = new StubHttpClientFactory();
            var downloader = new FileDownloadService(httpFactory, NullLogger<FileDownloadService>.Instance);
            var toolchain = new DotNetSdkToolchain(downloader, httpFactory, NullLogger<DotNetSdkToolchain>.Instance);
            var devHostService = Substitute.For<IModDevHostService>();
            var modManager = Substitute.For<IModManager>();

            var pluginManager = new ChatPluginManager(
                new ServiceCollection().BuildServiceProvider(),
                [],
                new Settings(new ServiceCollection().BuildServiceProvider()),
                Substitute.For<IRuntimeManager>(),
                NullLogger<ChatPluginManager>.Instance);

            var hostServices = new HostServiceContainer(
                new ServiceCollection()
                    .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
                    .AddSingleton<IChatPluginManager>(pluginManager)
                    .AddSingleton(Substitute.For<IChatPluginDisplaySink>())
                    .AddSingleton(toolchain)
                    .AddSingleton(devHostService)
                    .AddSingleton(modManager));

            var testAssembly = typeof(CreatorModTests).Assembly.Location;
            var hostFiles = Directory.GetFiles(AppContext.BaseDirectory, "*.dll")
                .Where(path => path != testAssembly && IsManaged(path))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            var engine = new ModEngine(
                new HostAssemblyCatalog(hostFiles),
                hostServices,
                new ModEngineOptions
                {
                    CollectionAttempts = 30,
                    CollectionDelay = TimeSpan.FromMilliseconds(50)
                });

            var definition = new ModDefinition(
                installation,
                store.GetDataDirectory(installation),
                RuntimeInformation.RuntimeIdentifier,
                "1.0.0",
                "1.0.0",
                "net11.0");

            return new CreatorHarness(
                root,
                hostServices,
                pluginManager,
                devHostService,
                modManager,
                engine,
                definition);
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            await PluginManager.DisposeAsync();
            await _services.DisposeAsync();
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }

        private static bool IsManaged(string path)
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

        private sealed class StubHttpClientFactory : IHttpClientFactory
        {
            public HttpClient CreateClient(string name) => new(new StubHandler(), disposeHandler: false);

            private sealed class StubHandler : HttpMessageHandler
            {
                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
        }
    }
}
