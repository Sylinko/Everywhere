using System.Runtime.CompilerServices;
using Avalonia.Media.Imaging;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;
using Everywhere.Common;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.DevHost;
using Everywhere.Modding.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Tabler.Avalonia;

namespace Everywhere.Mods.Creator.Tests;

/// <summary>
/// Exercises the staged <c>everywhere.creator</c> built-in opt-in mod inside <see cref="ModTestHost"/>,
/// verifying its two tools, consent hooks, Main/DevHost dispatch, and clean collectible hot unload.
/// </summary>
[NonParallelizable]
public sealed class CreatorModTests
{
    [Test]
    public async Task PackagedCreator_LoadsRegistersTwoToolsEnforcesConsentAndUnloadsCleanly()
    {
        var devHostService = Substitute.For<IModDevHostService>();
        var mockModManager = Substitute.For<IModManager>();

        await ModTestHost.RunAsync(
            async host =>
            {
                Assert.That(typeof(Entrance).Assembly.GetType("Everywhere.Chat.Plugins.BuiltIn.ModDevelopmentPlugin"), Is.Null);
                Assert.That(host.Mods.TryGetInfo("everywhere.creator", out var creatorInfo), Is.True);
                Assert.That(creatorInfo?.State, Is.EqualTo(ModState.Active));

                var pluginManager = host.Services.GetRequiredService<IChatPluginManager>();
                await host.DrainUIAsync();
                Assert.That(pluginManager.NativePlugins.Any(static p => p.Key == "mod.creator"), Is.True);

                AssertCreatorIconLoaded(pluginManager);
                await ExerciseCreatorToolsAsync(host.Services, pluginManager, devHostService, mockModManager);
                await host.DrainUIAsync();

                var unloaded = await host.ModManager.SetEnabledAsync("everywhere.creator", isEnabled: false);
                await host.DrainUIAsync();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(unloaded.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(unloaded));
                    Assert.That(host.ModManager.IsRestartRequired, Is.False);
                    Assert.That(host.ModManager.RestartDiagnostics, Is.Empty);
                    Assert.That(pluginManager.NativePlugins.Any(static p => p.Key == "mod.creator"), Is.False);
                }
            },
            new ModTestHostOptions
            {
                ConfigureServices = services =>
                {
                    services.Replace(ServiceDescriptor.Singleton(devHostService));
                    services.Replace(ServiceDescriptor.Singleton(mockModManager));
                }
            });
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
                Assert.That(encoded.Format, Is.EqualTo(ChatPluginImageFormat.Bitmap));
                Assert.That(encoded.Data.IsEmpty, Is.False);
                Assert.That(encoded.Data.Length, Is.LessThanOrEqualTo(32 * 1024));
            }

            using var stream = new MemoryStream(encoded.Data.ToArray(), writable: false);
            using var bitmap = new Bitmap(stream);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(bitmap.PixelSize.Width, Is.EqualTo(128));
                Assert.That(bitmap.PixelSize.Height, Is.EqualTo(128));
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ExerciseCreatorToolsAsync(
        IServiceProvider services,
        IChatPluginManager pluginManager,
        IModDevHostService devHostService,
        IModManager mockModManager
    )
    {
        var chat = services.GetRequiredService<IChatContextManager>().Current;
        var scope = await pluginManager.CreateScopeAsync(
            new AdvancedAssistantConfiguration(),
            chat,
            chat.Data.RootNode,
            null,
            CancellationToken.None);

        var creatorPlugin = scope.Plugins.Single(static p => p.Key == "mod.creator");
        var functions = creatorPlugin.Functions.ToDictionary(static f => f.Name, StringComparer.Ordinal);

        Assert.That(scope.TryGetBinding("mod__prepare_mod_dev_env", out _, out _), Is.False);
        Assert.That(scope.TryGetBinding("mod__manage_mod_dev_host", out var devHostBinding, out _), Is.True);
        Assert.That(scope.TryGetBinding("mod__manage_mod", out var manageModBinding, out _), Is.True);
        if (devHostBinding is null || manageModBinding is null)
        {
            return;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                functions.Keys,
                Is.EquivalentTo(["manage_mod_dev_host", "manage_mod"]));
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

        // manage_mod_dev_host(Status) returns host environment paths and handles 0, 1, and 2 sessions without throwing.
        devHostService.Sessions.Returns([]);
        var emptyStatus = await devHostBinding.InvokeAsync(
            services,
            new FunctionCallContent(
                "call-status-0",
                devHostBinding.Declaration.Name,
                new Dictionary<string, object?> { ["action"] = "Status" }),
            CancellationToken.None);
        Assert.That(
            emptyStatus.Result?.ToString(),
            Does.Contain("\"activeSessions\": []")
                .And.Contain("\"hostDirectory\"")
                .And.Contain("mod-host.json")
                .And.Contain("mod-dev-host"));

        var sessionA = Substitute.For<IModDevHostSession>();
        sessionA.SessionId.Returns("alpha");
        sessionA.ProcessId.Returns(101);
        sessionA.IsHeadless.Returns(true);
        sessionA.ProfileDirectory.Returns("/profile-a");
        sessionA.LogFilePath.Returns("/host-a.log");
        sessionA.ProcessLogPath.Returns("/proc-a.log");
        sessionA.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(
            new ModDevHostStatus("alpha", 101, true, true, false, "/profile-a", "/host-a.log", "/proc-a.log", ModLaunchMode.Normal, [], []));
        devHostService.Sessions.Returns([sessionA]);

        var singleStatus = await devHostBinding.InvokeAsync(
            services,
            new FunctionCallContent(
                "call-status-1",
                devHostBinding.Declaration.Name,
                new Dictionary<string, object?> { ["action"] = "Status" }),
            CancellationToken.None);
        Assert.That(
            singleStatus.Result?.ToString(),
            Does.Contain("\"sessionId\": \"alpha\"")
                .And.Contain("\"hostDirectory\"")
                .And.Contain("mod-host.json"));

        // manage_mod(DevHost) defaults to sole session and throws clearly on 0 or >1 sessions.
        sessionA.SetModEnabledAsync("sample.mod", true, false, Arg.Any<CancellationToken>()).Returns(
            new ModDevHostOperationOutcome(true, ModOperationStatus.Applied, "Enabled", []));
        var enableDevResult = await manageModBinding.InvokeAsync(
            services,
            new FunctionCallContent(
                "call-dev-enable",
                manageModBinding.Declaration.Name,
                new Dictionary<string, object?> { ["action"] = "Enable", ["target"] = "DevHost", ["modId"] = "sample.mod" }),
            CancellationToken.None);
        Assert.That(enableDevResult.Result?.ToString(), Does.Contain("\"target\": \"DevHost\"").And.Contain("\"sessionId\": \"alpha\""));

        var sessionB = Substitute.For<IModDevHostSession>();
        sessionB.SessionId.Returns("beta");
        sessionB.ProcessId.Returns(202);
        devHostService.Sessions.Returns([sessionA, sessionB]);

        var multiStatus = await devHostBinding.InvokeAsync(
            services,
            new FunctionCallContent(
                "call-status-2",
                devHostBinding.Declaration.Name,
                new Dictionary<string, object?> { ["action"] = "Status" }),
            CancellationToken.None);
        Assert.That(multiStatus.Result?.ToString(), Does.Contain("\"alpha\"").And.Contain("\"beta\""));

        var ambiguousError = await Assert.ThrowsAsync<HandledFunctionInvokingException>(() => manageModBinding.InvokeAsync(
            services,
            new FunctionCallContent(
                "call-dev-ambiguous",
                manageModBinding.Declaration.Name,
                new Dictionary<string, object?> { ["action"] = "List", ["target"] = "DevHost" }),
            CancellationToken.None));
        Assert.That(ambiguousError?.SubExceptionType, Is.EqualTo(HandledFunctionInvokingExceptionType.ArgumentError));

        // manage_mod(Main) routes directly to IModManager.
        mockModManager.SetEnabledAsync("sample.mod", true, false, false, Arg.Any<CancellationToken>())
            .Returns(new ModOperationResult { Status = ModOperationStatus.Applied, Message = "Main enabled" });
        var mainEnableResult = await manageModBinding.InvokeAsync(
            services,
            new FunctionCallContent(
                "call-main-enable",
                manageModBinding.Declaration.Name,
                new Dictionary<string, object?> { ["action"] = "Enable", ["target"] = "Main", ["modId"] = "sample.mod" }),
            CancellationToken.None);
        Assert.That(mainEnableResult.Result?.ToString(), Does.Contain("\"target\": \"Main\"").And.Contain("\"isSuccess\": true"));
        await mockModManager.Received(1).SetEnabledAsync("sample.mod", true, false, false, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ManageModMain_WhenTargetingCreatorSelf_RejectsPromptlyWithoutMutationAndAllowsSubsequentOperations()
    {
        var devHostService = Substitute.For<IModDevHostService>();

        await ModTestHost.RunAsync(
            async host =>
            {
                Assert.That(host.Mods.TryGetInfo("everywhere.creator", out var initialInfo), Is.True);
                Assert.That(initialInfo?.State, Is.EqualTo(ModState.Active));

                var pluginManager = host.Services.GetRequiredService<IChatPluginManager>();
                await host.DrainUIAsync();
                Assert.That(pluginManager.NativePlugins.Any(static p => p.Key == "mod.creator"), Is.True);

                var chat = host.Services.GetRequiredService<IChatContextManager>().Current;
                var scope = await pluginManager.CreateScopeAsync(
                    new AdvancedAssistantConfiguration(),
                    chat,
                    chat.Data.RootNode,
                    null,
                    CancellationToken.None);

                Assert.That(scope.TryGetBinding("mod__manage_mod", out var manageModBinding, out _), Is.True);
                Assert.That(manageModBinding, Is.Not.Null);

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var disableResult = await manageModBinding!.InvokeAsync(
                    host.Services,
                    new FunctionCallContent(
                        "call-self-disable",
                        manageModBinding.Declaration.Name,
                        new Dictionary<string, object?>
                        {
                            ["action"] = "Disable",
                            ["target"] = "Main",
                            ["modId"] = "everywhere.creator"
                        }),
                    cts.Token);

                var uninstallResult = await manageModBinding.InvokeAsync(
                    host.Services,
                    new FunctionCallContent(
                        "call-self-uninstall",
                        manageModBinding.Declaration.Name,
                        new Dictionary<string, object?>
                        {
                            ["action"] = "Uninstall",
                            ["target"] = "Main",
                            ["modId"] = "everywhere.creator"
                        }),
                    cts.Token);

                var creatorDir = host.StagedModPaths.Single();
                var reloadResult = await manageModBinding.InvokeAsync(
                    host.Services,
                    new FunctionCallContent(
                        "call-self-reload",
                        manageModBinding.Declaration.Name,
                        new Dictionary<string, object?>
                        {
                            ["action"] = "ImportOrReload",
                            ["target"] = "Main",
                            ["path"] = creatorDir
                        }),
                    cts.Token);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(disableResult.Result?.ToString(), Does.Contain("\"isSuccess\": false").And.Contain("\"status\": \"Failed\""));
                    Assert.That(uninstallResult.Result?.ToString(), Does.Contain("\"isSuccess\": false").And.Contain("\"status\": \"Failed\""));
                    Assert.That(reloadResult.Result?.ToString(), Does.Contain("\"isSuccess\": false").And.Contain("\"status\": \"Failed\""));
                    Assert.That(host.ModManager.IsRestartRequired, Is.False);
                    Assert.That(host.ModManager.RestartDiagnostics, Is.Empty);
                    Assert.That(host.Mods.TryGetInfo("everywhere.creator", out var afterAttempt), Is.True);
                    Assert.That(afterAttempt?.State, Is.EqualTo(ModState.Active));
                    Assert.That(host.ModManager.InstalledMods.Single(static m => m.Id == "everywhere.creator").IsEnabled, Is.True);
                    Assert.That(pluginManager.NativePlugins.Any(static p => p.Key == "mod.creator"), Is.True);
                }

                // Outside the creator tool invocation, external callers can still cleanly disable and unload Creator.
                var unloaded = await host.ModManager.SetEnabledAsync("everywhere.creator", isEnabled: false);
                await host.DrainUIAsync();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(unloaded.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(unloaded));
                    Assert.That(host.ModManager.IsRestartRequired, Is.False);
                    Assert.That(host.ModManager.RestartDiagnostics, Is.Empty);
                    Assert.That(pluginManager.NativePlugins.Any(static p => p.Key == "mod.creator"), Is.False);
                }
            },
            new ModTestHostOptions
            {
                ConfigureServices = services => services.Replace(ServiceDescriptor.Singleton(devHostService))
            });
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

    private static string Describe(ModOperationResult result) =>
        string.Join("; ", result.Diagnostics.Select(static diagnostic => $"{diagnostic.Code}:{diagnostic.Detail}"));
}
