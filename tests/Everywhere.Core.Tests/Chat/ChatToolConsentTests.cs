using System.Reflection;
using System.Text.Json;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Everywhere.AI;
using Everywhere.AI.Prompts;
using Everywhere.Automation;
using Everywhere.Chat;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;
using Everywhere.Chat.Plugins.BuiltIn;
using Everywhere.Configuration;
using Everywhere.Harness;
using Everywhere.Harness.Mcp;
using Everywhere.I18N;
using Everywhere.Skills;
using Everywhere.Statistics;
using Everywhere.Storage;
using Everywhere.Utilities;
using Tabler.Avalonia;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NSubstitute;
using LocaleKey = Everywhere.Core.I18N.LocaleKey;

namespace Everywhere.Core.Tests.Chat;

/// <summary>
/// Exercises outer approval and pre-call display hooks through <see cref="ChatService"/> with plugin snapshots.
/// </summary>
[NonParallelizable]
public sealed class ChatToolConsentTests
{
    /// <summary>
    /// MCP custom approval must work after the live plugin has become an ordinary chat snapshot.
    /// </summary>
    [AvaloniaTest]
    public async Task McpSnapshot_AllowToolGroup_RemembersStableKeyAndBypassesNextPrompt()
    {
        using var harness = new ConsentHarness(isMcp: true, ToolApprovalMode.Ask, consentHook: null);
        Assert.That(harness.Context.ChatPlugin, Is.TypeOf<McpChatPluginSnapshot>());

        var invocation = harness.InvokeAsync();
        var request = await harness.GetRequestAsync();
        Assert.That(
            request.HeaderKey,
            Is.EqualTo(
                new FormattedDynamicLocaleKey(
                    LocaleKey.ChatPluginConsentRequest_MCP_Header,
                    harness.Context.ChatFunction.HeaderKey)));
        var option = request.CustomOptions?.Single() ?? throw new AssertionException("Missing tool-group approval.");
        Assert.That(option.Key, Is.EqualTo(ToolConsentOption.BypassPluginApproval));
        request.Command.Execute(new ConsentDecision(ConsentDecisionKind.Custom, null, option));

        var firstResult = await invocation;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstResult.Error?.InnerException, Is.TypeOf<NullReferenceException>());
            Assert.That(harness.Settings.Plugin.ToolBypassApprovalRulesets.GetPluginRule(harness.Context.ChatPlugin), Is.True);
            Assert.That(harness.Context.FunctionCallChatMessage.IsWaitingForUserInput, Is.False);
        }

        var secondResult = await harness.InvokeAsync();
        Assert.That(secondResult.Error?.InnerException, Is.TypeOf<NullReferenceException>());
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Assert.That(harness.Context.ChatContext.UserInterfaceBroker.ChatPluginUserInterfaceItems, Is.Empty);
    }

    /// <summary>
    /// A null hook decision preserves host approval; explicit decisions and bypass rules avoid prompting.
    /// </summary>
    [AvaloniaTest]
    [TestCase(null, ToolApprovalMode.Ask, false, 1, 1)]
    [TestCase(true, ToolApprovalMode.Ask, false, 1, 1)]
    [TestCase(false, ToolApprovalMode.Ask, false, 1, 0)]
    [TestCase(null, ToolApprovalMode.Auto, false, 1, 1)]
    [TestCase(false, ToolApprovalMode.FullAccess, false, 0, 1)]
    [TestCase(false, ToolApprovalMode.Ask, true, 0, 1)]
    public async Task NativeSnapshot_ConsentHook_PreservesApprovalPipeline(
        bool? decision,
        ToolApprovalMode mode,
        bool hasRememberedApproval,
        int expectedHookCalls,
        int expectedExecutions)
    {
        var hookCalls = 0;
        FunctionCallContent? observedCall = null;
        using var harness = new ConsentHarness(
            isMcp: false,
            mode,
            (context, request) =>
            {
                hookCalls++;
                observedCall = context.FunctionCallContent;
                request.HeaderKey = new DirectLocaleKey("Custom request");
                request.RememberMasks = RequestConsentRememberMasks.AllowOnce;
                return decision;
            });
        if (hasRememberedApproval)
        {
            harness.Settings.Plugin.ToolBypassApprovalRulesets[ToolSettingsKey.ForPlugin(harness.Context.ChatPlugin)] = true;
        }

        var invocation = harness.InvokeAsync();
        if (decision is null && mode == ToolApprovalMode.Ask && !hasRememberedApproval)
        {
            var request = await harness.GetRequestAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(request.HeaderKey.ToString(), Is.EqualTo("Custom request"));
                Assert.That(request.RememberMasks, Is.EqualTo(RequestConsentRememberMasks.AllowOnce));
                Assert.That(harness.Context.FunctionCallChatMessage.IsWaitingForUserInput, Is.True);
            }
            request.Command.Execute(ConsentDecision.AllowOnce);
        }

        await invocation;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hookCalls, Is.EqualTo(expectedHookCalls));
            if (hookCalls > 0) Assert.That(observedCall, Is.SameAs(harness.Context.FunctionCallContent));
            Assert.That(harness.ExecutionCount, Is.EqualTo(expectedExecutions));
            Assert.That(harness.ReviewCount, Is.EqualTo(mode == ToolApprovalMode.Auto ? 1 : 0));
            Assert.That(harness.Context.FunctionCallChatMessage.IsWaitingForUserInput, Is.False);
        }
    }

    /// <summary>
    /// Verifies that the display block created by <see cref="BeforeCallHook"/> is appended as a fallback when outer approval denies.
    /// </summary>
    [AvaloniaTest]
    public async Task NativeSnapshot_BeforeCallHook_ProvidesFallbackDisplayBlockOnDeny()
    {
        var expectedBlock = new ChatPluginTextDisplayBlock("Preview payload");
        using var harness = new ConsentHarness(
            isMcp: false,
            ToolApprovalMode.Ask,
            consentHook: static (_, _) => false,
            beforeCallHook: _ => expectedBlock);

        var displayBlock = harness.Context.ChatFunction.BeforeCallHook?.Invoke(harness.Context.FunctionCallContent);
        var result = await harness.InvokeAsync(displayBlock);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Error, Is.Null);
            Assert.That(harness.ExecutionCount, Is.Zero);
            Assert.That(harness.Context.FunctionCallChatMessage.DisplaySink.Items, Has.Count.EqualTo(1));
            Assert.That(harness.Context.FunctionCallChatMessage.DisplaySink.Items[0], Is.SameAs(expectedBlock));
        }
    }

    /// <summary>
    /// On-demand review from a pending consent card must report risks back to the user without prematurely failing the call or changing the mode.
    /// </summary>
    [AvaloniaTest]
    public async Task ConsentReviewHandler_ReviewOnceDenied_DoesNotDirtyDenialStateOrChangeMode()
    {
        using var harness = new ConsentHarness(
            isMcp: false,
            ToolApprovalMode.Ask,
            consentHook: null,
            reviewResultFactory: () => ToolApprovalResult.Deny("Potentially destructive command"));

        var invocation = harness.InvokeAsync();
        var request = await harness.GetRequestAsync();
        Assert.That(request.ReviewHandler, Is.Not.Null);

        var review = await request.ReviewHandler!.ReviewOnceAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(review.IsAllowed, Is.False);
            Assert.That(review.Reason, Is.EqualTo("Potentially destructive command"));
            Assert.That(harness.Context.HasApprovalDenied, Is.False);
            Assert.That(harness.Context.ApprovalFailure, Is.Null);
            Assert.That(harness.Context.FunctionCallChatMessage.ErrorMessageKey, Is.Null);
            Assert.That(harness.Context.ApprovalMode, Is.EqualTo(ToolApprovalMode.Ask));
            Assert.That(harness.Settings.Plugin.ApprovalMode, Is.EqualTo(ToolApprovalMode.Ask));
        }

        request.Command.Execute(ConsentDecision.AllowOnce);
        await invocation;
        Assert.That(harness.ExecutionCount, Is.EqualTo(1));
    }

    /// <summary>
    /// Choosing "Always approve for me" from a consent card updates persisted settings, active generation state, and invocation mode.
    /// </summary>
    [AvaloniaTest]
    public async Task ConsentReviewHandler_EnableAutoApprovalAndReview_UpdatesPersistedGenerationAndInvocationMode()
    {
        using var harness = new ConsentHarness(isMcp: false, ToolApprovalMode.Ask, consentHook: null);
        Assert.That(harness.PersistentState.HasAcknowledgedAutoApproval, Is.False);

        var invocation = harness.InvokeAsync();
        var request = await harness.GetRequestAsync();
        Assert.That(request.ReviewHandler, Is.Not.Null);
        Assert.That(request.ReviewHandler!.NeedsAutoApprovalConfirmation, Is.True);

        request.ReviewHandler.AcknowledgeAutoApproval();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.PersistentState.HasAcknowledgedAutoApproval, Is.True);
            Assert.That(request.ReviewHandler.NeedsAutoApprovalConfirmation, Is.False);
        }

        var review = await request.ReviewHandler.EnableAutoApprovalAndReviewAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(review.IsAllowed, Is.True);
            Assert.That(harness.Settings.Plugin.ApprovalMode, Is.EqualTo(ToolApprovalMode.Auto));
            Assert.That(harness.Context.GenerationContext.ApprovalState.Mode, Is.EqualTo(ToolApprovalMode.Auto));
            Assert.That(harness.Context.ApprovalMode, Is.EqualTo(ToolApprovalMode.Auto));
            Assert.That(harness.ReviewCount, Is.EqualTo(1));
        }

        request.Command.Execute(ConsentDecision.AllowOnce);
        await invocation;
        Assert.That(harness.ExecutionCount, Is.EqualTo(1));
    }

    /// <summary>
    /// Verifies that <see cref="OfficeCLIPlugin"/> prompts with a command-line preview in Ask mode and blocks execution when denied
    /// (regression test for GHSA-g685-p4v7-x6j9).
    /// </summary>
    [AvaloniaTest]
    public async Task OfficeCLI_AskMode_PromptsWithCommandPreviewAndBlocksExecutionWhenDenied()
    {
        const string commandLine = "view sample.docx screenshot -o C:/outside/victim.txt";
        var officePlugin = new OfficeCLIPlugin(NullLogger<OfficeCLIPlugin>.Instance);
        var officeFunction = officePlugin.GetChatFunctions().Single();
        using var harness = new ConsentHarness(
            isMcp: false,
            ToolApprovalMode.Ask,
            consentHook: null,
            plugin: officePlugin,
            function: officeFunction,
            arguments: new Dictionary<string, object?> { ["commandLine"] = commandLine });

        var displayBlock = harness.Context.ChatFunction.BeforeCallHook?.Invoke(harness.Context.FunctionCallContent);
        var invocation = harness.InvokeAsync(displayBlock);
        var request = await harness.GetRequestAsync();

        var previewBlock = request.DisplayBlock as ChatPluginCodeBlockDisplayBlock
            ?? throw new AssertionException("Missing command preview block.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(previewBlock.Code, Is.EqualTo(commandLine));
            Assert.That(previewBlock.Language, Is.EqualTo("bash"));
        }

        request.Command.Execute(ConsentDecision.Deny());
        var result = await invocation;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Error, Is.Null);
            Assert.That(harness.Context.FunctionCallChatMessage.DisplaySink.Items, Has.Count.EqualTo(1));
            Assert.That(harness.Context.FunctionCallChatMessage.DisplaySink.Items[0], Is.SameAs(previewBlock));
            Assert.That(harness.Context.FunctionCallChatMessage.IsWaitingForUserInput, Is.False);
        }
    }

    private sealed class ConsentHarness : IDisposable
    {
        public Settings Settings { get; } = new(Substitute.For<IServiceProvider>());
        public PersistentState PersistentState { get; } = new(new InMemoryKeyValueStorage());
        public FunctionCallContext Context { get; }
        public int ExecutionCount { get; private set; }
        public int ReviewCount { get; private set; }

        private readonly ChatPlugin _plugin;
        private readonly ChatData _chatData;
        private readonly RootChatContext _rootChatContext;
        private readonly ModelSession _session;
        private readonly GenerationContext _generation;
        private readonly ChatService _service;
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));

        public ConsentHarness(
            bool isMcp,
            ToolApprovalMode mode,
            PermissionConsentHook? consentHook,
            BeforeCallHook? beforeCallHook = null,
            Func<ToolApprovalResult>? reviewResultFactory = null,
            ChatPlugin? plugin = null,
            ChatFunction? function = null,
            IDictionary<string, object?>? arguments = null)
        {
            _plugin = plugin ?? (isMcp ?
                new McpChatPlugin(new StdioMcpTransportConfiguration { Name = "Remote", Command = "npx" }) :
                new TestPlugin());
            var targetFunction = function ?? (isMcp ?
                CreateMcpFunction() :
                new NativeChatFunction(
                    () =>
                    {
                        ExecutionCount++;
                        return "approved";
                    },
                    ChatFunctionPermissions.All,
                    beforeCallHook: beforeCallHook,
                    permissionConsentHook: consentHook,
                    functionName: "consent_probe"));

            var snapshot = _plugin.CreateSnapshot(new NumberedDeduplicator(), new NumberedDeduplicator(), [targetFunction]);
            var binding = snapshot.Bindings[0];

            _chatData = new ChatData();
            _rootChatContext = new RootChatContext(_chatData, null);
            _session = Substitute.For<ModelSession>(
                new AdvancedAssistantConfiguration(),
                new ModelConnection(ModelProviderSchema.OpenAI, "https://example.invalid", null, new HttpClient(), null));
            _session.Dialect.Returns("openai");
            _session.ChatClient.Returns(Substitute.For<IChatClient>());

            var services = new ServiceCollection()
                .AddSingleton(Settings)
                .AddSingleton(PersistentState)
                .BuildServiceProvider();

            _generation = new GenerationContext(
                services,
                _session,
                null,
                Substitute.For<IPromptRenderer>(),
                "constraints",
                Modalities.Text,
                80,
                -1,
                new GenerationApprovalState(mode),
                isConversationTurn: true,
                _chatData.SelectedNodes[^1]);

            var call = new FunctionCallContent(Guid.NewGuid().ToString(), binding.Declaration.Name, arguments);
            var reviewer = Substitute.For<IToolApprovalReviewer>();
            reviewer.ReviewApprovalAsync(
                    Arg.Any<FunctionCallContext>(),
                    Arg.Any<ToolApprovalScope?>(),
                    Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    ReviewCount++;
                    return Task.FromResult(reviewResultFactory?.Invoke() ?? ToolApprovalResult.Allow("Reviewed"));
                });
            Context = new FunctionCallContext(
                _generation.Services,
                _rootChatContext,
                binding,
                new FunctionCallChatMessage(TablerIconKind.File, new DirectLocaleKey("test")),
                call,
                Settings.Plugin.ToolBypassApprovalRulesets,
                _generation,
                reviewer);

            _service = new ChatService(
                Substitute.For<IChatContextManager>(),
                Substitute.For<IChatPluginManager>(),
                Substitute.For<IModelSessionFactory>(),
                null!,
                Substitute.For<IBlobStorage>(),
                Settings,
                Substitute.For<IPromptService>(),
                Substitute.For<ISkillPromptProvider>(),
                new ModAttachmentRegistry(),
                new ChatToolRulesetRegistry(),
                Substitute.For<IStatisticsRecorder>(),
                null!,
                Substitute.For<IVisualContextScanEffect>(),
                Substitute.For<IServiceProvider>(),
                Substitute.For<ILogger<ChatService>>());
        }

        private static McpChatFunction CreateMcpFunction()
        {
            var tool = (ManagedMcpClientTool)(Activator.CreateInstance(
                    typeof(ManagedMcpClientTool),
                    BindingFlags.Instance | BindingFlags.NonPublic,
                    null,
                    [new Tool { Name = "search", InputSchema = JsonElement.Parse("""{"type":"object","properties":{}}""") }, null, "search"],
                    null) ??
                throw new AssertionException("Missing managed tool constructor."));
            return new McpChatFunction(tool);
        }

        public Task<(ToolResultRecord Record, Exception? Error)> InvokeAsync(ChatPluginDisplayBlock? displayBlock = null)
        {
            var method = typeof(ChatService).GetMethod("InvokeFunctionAsync", BindingFlags.Instance | BindingFlags.NonPublic) ??
                throw new AssertionException("Missing invocation method.");
            return (Task<(ToolResultRecord Record, Exception? Error)>)(method.Invoke(
                    _service,
                    [_session, Context.FunctionCallContent, Context, displayBlock, _timeout.Token]) ??
                throw new AssertionException("Missing invocation task."));
        }

        public async Task<ChatPluginUserInterfaceConsentRequestItem> GetRequestAsync()
        {
            var deadline = Environment.TickCount64 + 2000;
            while (true)
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var items = Context.ChatContext.UserInterfaceBroker.ChatPluginUserInterfaceItems
                    .OfType<ChatPluginUserInterfaceConsentRequestItem>()
                    .ToArray();
                if (items.Length > 0 || Environment.TickCount64 >= deadline)
                {
                    return items.Single();
                }

                await Task.Delay(10);
            }
        }

        public void Dispose()
        {
            _timeout.Cancel();
            Context.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _generation.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _rootChatContext.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _chatData.Dispose();
            _plugin.Dispose();
            _session.Dispose();
            _timeout.Dispose();
        }
    }

    private sealed class TestPlugin() : BuiltInChatPlugin("consent")
    {
        public override IDynamicLocaleKey HeaderKey { get; } = new DirectLocaleKey("Consent tool");
        public override IDynamicLocaleKey DescriptionKey { get; } = new DirectLocaleKey("Consent test");
    }
}
