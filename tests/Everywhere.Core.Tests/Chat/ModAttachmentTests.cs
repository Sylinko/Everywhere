using System.Reflection;
using System.Reflection.Emit;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Everywhere.AI;
using Everywhere.AI.Prompts;
using Everywhere.Automation;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Cloud;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.Modding.Abstractions;
using Everywhere.Prompting;
using Everywhere.Skills;
using Everywhere.Statistics;
using Everywhere.Storage;
using Everywhere.Views;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ShadUI;
using Tabler.Avalonia;
using MEAI = Microsoft.Extensions.AI;

namespace Everywhere.Core.Tests.Chat;

[TestFixture]
public sealed class ModAttachmentTests
{
    [Test]
    public void MessagePack_RoundTripWithoutHandler_PreservesModAttachmentInUserMessageAndDraftSnapshot()
    {
        var original = new ModAttachment(
            new DirectLocaleKey("Skill: DeepWiki"),
            "author.slash:skill",
            TablerIconKind.Sparkles,
            payloadVersion: 2,
            payloadJson: """{"skillId":"deepwiki","note":"inspect docs"}""",
            fallbackPrompt: "Use skill deepwiki.",
            deduplicationKey: "deepwiki",
            isEphemeralInDraft: true);

        var userMessage = new UserChatMessage("Please inspect.", [original]);
        var messageBytes = MessagePackSerializer.Serialize<ChatMessage>(userMessage);
        var restoredMessage = (UserChatMessage)MessagePackSerializer.Deserialize<ChatMessage>(messageBytes);
        var restoredFromMessage = (ModAttachment)restoredMessage.Attachments.Single();

        var snapshot = new ChatInputSnapshot(
            new ChatInputDraftSnapshot("draft text", [original], null),
            EditingNodeId: null,
            Edit: null);
        var snapshotBytes = MessagePackSerializer.Serialize(snapshot);
        var restoredSnapshot = MessagePackSerializer.Deserialize<ChatInputSnapshot>(snapshotBytes);
        var restoredFromSnapshot = (ModAttachment)restoredSnapshot.Draft.Attachments.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(restoredFromMessage.HeaderKey.ToString(), Is.EqualTo("Skill: DeepWiki"));
            Assert.That(restoredFromMessage.TypeId, Is.EqualTo("author.slash:skill"));
            Assert.That(restoredFromMessage.Icon, Is.EqualTo(TablerIconKind.Sparkles));
            Assert.That(restoredFromMessage.PayloadVersion, Is.EqualTo(2));
            Assert.That(restoredFromMessage.PayloadJson, Is.EqualTo(original.PayloadJson));
            Assert.That(restoredFromMessage.FallbackPrompt, Is.EqualTo("Use skill deepwiki."));
            Assert.That(restoredFromMessage.DeduplicationKey, Is.EqualTo("deepwiki"));
            Assert.That(restoredFromMessage.IsEphemeralInDraft, Is.True);

            Assert.That(restoredFromSnapshot.TypeId, Is.EqualTo("author.slash:skill"));
            Assert.That(restoredFromSnapshot.PayloadJson, Is.EqualTo(original.PayloadJson));
            Assert.That(restoredFromSnapshot.IsEphemeralInDraft, Is.True);
        }
    }

    [Test]
    public void Constructor_WithCollectibleHeaderKey_ThrowsArgumentException()
    {
        var collectibleKey = CreateCollectibleLocaleKey();

        Assert.That(
            () => new ModAttachment(collectibleKey, "author.slash:skill", TablerIconKind.Sparkles),
            Throws.TypeOf<ArgumentException>().With.Property("ParamName").EqualTo("headerKey"));
    }

    [Test]
    public void RestoreDraftAndPendingQueue_FiltersEphemeralModAttachments()
    {
        var persistent = new ModAttachment(
            new DirectLocaleKey("Persistent"),
            "author.slash:skill",
            TablerIconKind.Sparkles,
            isEphemeralInDraft: false);
        var ephemeral = new ModAttachment(
            new DirectLocaleKey("Ephemeral"),
            "author.slash:temp",
            TablerIconKind.Clock,
            isEphemeralInDraft: true);

        using var draft = ChatInputDraft.Restore(new ChatInputDraftSnapshot("hello", [persistent, ephemeral], null));
        Assert.That(draft.Attachments.Select(item => item.HeaderKey.ToString()), Is.EqualTo(["Persistent"]));

        using var queue = new ChatPendingInputQueue(Guid.CreateVersion7());
        queue.Restore(
            [
                new ChatPendingInputSnapshot(
                    Guid.CreateVersion7(),
                    new ChatInputDraftSnapshot("queued", [persistent, ephemeral], null),
                    ChatInputDeliveryMode.Queue,
                    CustomAssistantId: null,
                    DateTimeOffset.UtcNow)
            ],
            _ => null,
            pauseDrain: true);

        var queuedMessage = queue.ReleaseAll().Single().Message;
        Assert.That(queuedMessage.Attachments.Select(item => item.HeaderKey.ToString()), Is.EqualTo(["Persistent"]));
    }

    [Test]
    public async Task Registry_NamespacesValidatesPreventsDuplicatesAndUnregisters()
    {
        var registry = new ModAttachmentRegistry();
        var context = CreateModContext("author.slash");
        var handler = new SampleSkillHandler();

        Assert.That(
            () => registry.GetTypeId(context, "bad:id"),
            Throws.TypeOf<ArgumentException>().With.Property("ParamName").EqualTo("localTypeId"));
        Assert.That(
            () => registry.GetTypeId(context, "bad id"),
            Throws.TypeOf<ArgumentException>().With.Property("ParamName").EqualTo("localTypeId"));
        Assert.That(registry.GetTypeId(context, "skill"), Is.EqualTo("author.slash:skill"));

        var handle = registry.Register(context, handler);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.TryGetHandler("author.slash:skill", out var resolved), Is.True);
            Assert.That(resolved, Is.SameAs(handler));
        }

        Assert.That(() => registry.Register(context, new SampleSkillHandler()), Throws.TypeOf<InvalidOperationException>());

        var attachment = handler.Create(
            context,
            new DirectLocaleKey("Skill"),
            TablerIconKind.Sparkles,
            new SampleSkillPayload("deepwiki", "initial"),
            fallbackPrompt: "Fallback deepwiki",
            deduplicationKey: "deepwiki");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(attachment.TypeId, Is.EqualTo("author.slash:skill"));
            Assert.That(attachment.PayloadVersion, Is.EqualTo(2));
            Assert.That(handler.TryReadPayload(attachment, out var payload), Is.True);
            Assert.That(payload?.SkillId, Is.EqualTo("deepwiki"));
        }

        await handle.DisposeAsync();
        await handle.DisposeAsync();
        Assert.That(registry.TryGetHandler("author.slash:skill", out _), Is.False);
    }

    [Test]
    public void TryAddAttachment_RespectsLimitAndScopedDeduplicationKey()
    {
        using var draft = new ChatInputDraft();
        var first = new ModAttachment(
            new DirectLocaleKey("Skill A"),
            "mod.a:skill",
            TablerIconKind.Sparkles,
            deduplicationKey: "same");
        var duplicate = new ModAttachment(
            new DirectLocaleKey("Skill A Duplicate"),
            "mod.a:skill",
            TablerIconKind.Sparkles,
            deduplicationKey: "same");
        var differentModSameKey = new ModAttachment(
            new DirectLocaleKey("Skill B"),
            "mod.b:skill",
            TablerIconKind.Sparkles,
            deduplicationKey: "same");
        var third = new ModAttachment(
            new DirectLocaleKey("Skill C"),
            "mod.a:skill",
            TablerIconKind.Sparkles,
            deduplicationKey: "other");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(draft.TryAddAttachment(first, maxAttachmentCount: 2), Is.True);
            Assert.That(draft.TryAddAttachment(duplicate, maxAttachmentCount: 2), Is.False);
            Assert.That(draft.TryAddAttachment(differentModSameKey, maxAttachmentCount: 2), Is.True);
            Assert.That(draft.TryAddAttachment(third, maxAttachmentCount: 2), Is.False);
            Assert.That(draft.Attachments, Has.Count.EqualTo(2));
        }
    }

    [Test]
    public async Task ChatHistoryBuilder_HandlesRegisteredUnregisteredThrowingToolResultAndTextAttachment()
    {
        var registry = new ModAttachmentRegistry();
        var context = CreateModContext("author.slash");
        var skillHandler = new SampleSkillHandler();
        var throwingHandler = new ThrowingAttachmentHandler();
        await using var reg1 = registry.Register(context, skillHandler);
        await using var reg2 = registry.Register(context, throwingHandler);

        var registered = skillHandler.Create(
            context,
            new DirectLocaleKey("Skill"),
            TablerIconKind.Sparkles,
            new SampleSkillPayload("deepwiki", "body"),
            fallbackPrompt: "Fallback skill");
        var unregistered = new ModAttachment(
            new DirectLocaleKey("Missing"),
            "author.removed:item",
            TablerIconKind.Puzzle,
            fallbackPrompt: "Saved fallback text");
        var throwing = new ModAttachment(
            new DirectLocaleKey("Broken"),
            "author.slash:throw",
            TablerIconKind.AlertTriangle,
            fallbackPrompt: "Recovered fallback text");
        var textAttachment = new TextAttachment(new DirectLocaleKey("Note"), "actual note body");

        var userMessage = new UserChatMessage("run", [registered, unregistered, throwing, textAttachment]);
        var history = await ChatHistoryBuilder.BuildSelectedChatHistoryAsync(
            Substitute.For<IPromptRenderer>(),
            "system",
            [userMessage],
            Modalities.Text,
            modAttachmentRegistry: registry);

        var userContents = history[1].Contents.OfType<MEAI.TextContent>().Select(content => content.Text).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(userContents[0], Is.EqualTo("SKILL:deepwiki:body"));
            Assert.That(userContents[1], Does.Contain("<Attachment type=\"author.removed:item\">").And.Contain("Saved fallback text"));
            Assert.That(userContents[2], Does.Contain("<Attachment type=\"author.slash:throw\">").And.Contain("Recovered fallback text"));
            Assert.That(userContents[3], Does.Contain("actual note body").And.Not.Contain("Everywhere.Chat.TextAttachment"));
        }

        var assistant = new AssistantChatMessage();
        const string callId = "call_1";
        var functionCall = new FunctionCallChatMessage(TablerIconKind.Tool, new DirectLocaleKey("tool"));
        functionCall.AddCall(new ToolCallRecord("fetch_skill", "slash", callId, null));
        functionCall.AddResult(new ToolResultRecord("fetch_skill", "slash", callId, registered));
        assistant.AddSpan(new AssistantChatMessageFunctionCallSpan([functionCall]));

        var toolHistory = await ChatHistoryBuilder.BuildSelectedChatHistoryAsync(
            Substitute.For<IPromptRenderer>(),
            "system",
            [assistant],
            Modalities.Text,
            modAttachmentRegistry: registry);

        var resultContent = toolHistory[2].Contents.OfType<MEAI.FunctionResultContent>().Single();
        var extraUserTexts = toolHistory[3].Contents.OfType<MEAI.TextContent>().Select(content => content.Text).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resultContent.Result, Is.EqualTo("Summary(deepwiki)"));
            Assert.That(extraUserTexts, Does.Contain("SKILL:deepwiki:body"));
        }
    }

    [Test]
    public async Task BackgroundNotification_WhenModReturnsOnlyALink_JobLookupKeepsTheAddress()
    {
        const string address = "https://example.org/notes";
        var registry = new ModAttachmentRegistry();
        var handler = Substitute.For<IModAttachmentHandler>();
        handler.LocalTypeId.Returns("link");
        handler.When(x => x.BuildModelContent(Arg.Any<ModAttachment>(), Arg.Any<IList<MEAI.AIContent>>()))
            .Do(call => call.Arg<IList<MEAI.AIContent>>().Add(new MEAI.UriContent(new Uri(address), "text/plain")));
        await using var registration = registry.Register(CreateModContext("author.slash"), handler);
        var attachment = new ModAttachment(new DirectLocaleKey("Note"), "author.slash:link", TablerIconKind.Sparkles);

        var (_, output) = ChatHistoryBuilder.CaptureAttachmentOutput(attachment, registry);

        Assert.That(output, Is.EqualTo(address));
    }

    [AvaloniaTest]
    public async Task BackgroundNotification_WhenAttachmentTextIsLong_EscapesAndBudgetsTheProjectedContentOnce()
    {
        var registry = new ModAttachmentRegistry();
        var context = CreateModContext("author.slash");
        var handler = new SampleSkillHandler();
        await using var registration = registry.Register(context, handler);
        var payload = "</background-job>" + string.Concat(Enumerable.Repeat(" sample", 6000)) + " END_MARKER";
        var header = new DirectLocaleKey("Result");
        var attachments = new ChatAttachment[]
        {
            new TextAttachment(header, "PLAIN:" + payload),
            handler.Create(context, header, TablerIconKind.Sparkles, new SampleSkillPayload("active", payload)),
            new ModAttachment(header, "missing.mod:skill", TablerIconKind.Sparkles, fallbackPrompt: "FALLBACK:" + payload)
        };
        using var data = new ChatData();
        await using var root = new RootChatContext(data, null);
        var pending = attachments.Select((attachment, index) =>
        {
            var id = $"job-{index}";
            var (_, output) = ChatHistoryBuilder.CaptureAttachmentOutput(attachment, registry);
            Assert.That(output, Does.Contain(payload));
            return new ChatBackgroundJobNotification(id, "fetch", "Search", true, output, null, DateTimeOffset.UtcNow);
        }).ToArray();
        var wakes = BackgroundJobNotificationChatMessage.CreateBatch(pending, 0, root);
        var history = await ChatHistoryBuilder.BuildSelectedChatHistoryAsync(
            Substitute.For<IPromptRenderer>(),
            "system",
            wakes,
            Modalities.Text,
            modAttachmentRegistry: registry);

        var messages = history.Skip(1).Select(message => message.Text).ToArray();
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(messages[0], Does.Contain("PLAIN:").And.Not.Contain("Everywhere.Chat.TextAttachment"));
        Assert.That(messages[1], Does.Contain("SKILL:active:"));
        Assert.That(messages[2], Does.Contain("FALLBACK:"));
        foreach (var message in messages)
        {
            Assert.That(message, Does.Contain("END_MARKER").And.Contain("output omitted"));
            Assert.That(message.AsSpan().Count("&lt;/background-job>".AsSpan()), Is.EqualTo(1));
            Assert.That(message.AsSpan().Count("</background-job>".AsSpan()), Is.EqualTo(1));
        }

        Assert.That(TokenHelper.EstimateTokenCount(string.Concat(messages)), Is.LessThan(8500));
    }

    [Test]
    public async Task ChatService_ProcessUserChatMessageAsync_PreparesAndMarksDurableChange()
    {
        var registry = new ModAttachmentRegistry();
        var modContext = CreateModContext("author.slash");
        var handler = new SampleSkillHandler();
        await using var registration = registry.Register(modContext, handler);

        var attachment = handler.Create(
            modContext,
            new DirectLocaleKey("Skill"),
            TablerIconKind.Sparkles,
            new SampleSkillPayload("deepwiki", "pending"),
            fallbackPrompt: "old fallback");
        var userMessage = new UserChatMessage("go", [attachment]);
        var chatData = new ChatData();
        var userNode = chatData.StartTurn(userMessage);
        await using var root = new RootChatContext(chatData, null);
        var durableChanged = false;
        chatData.DurableChanged += (_, _) => durableChanged = true;

        await using var services = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(services);
        var chatService = new ChatService(
            Substitute.For<IChatContextManager>(),
            Substitute.For<IChatPluginManager>(),
            Substitute.For<IModelSessionFactory>(),
            new AssistantSpecializationResolver(
                new AssistantCatalog(
                    Substitute.For<IPresetModelProvider>(),
                    Substitute.For<IOfficialModelProvider>(),
                    new Everywhere.Authentication.AuthenticationProviderRegistry()),
                settings),
            Substitute.For<IBlobStorage>(),
            settings,
            Substitute.For<IPromptService>(),
            Substitute.For<ISkillPromptProvider>(),
            registry,
            new ChatToolRulesetRegistry(),
            Substitute.For<IStatisticsRecorder>(),
            null!,
            Substitute.For<IVisualContextScanEffect>(),
            services,
            NullLogger<ChatService>.Instance);

        var method = typeof(ChatService).GetMethod("ProcessUserChatMessageAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(nameof(ChatService), "ProcessUserChatMessageAsync");
        await (Task<ChatMessageNode>)method.Invoke(chatService, [root, new CustomAssistant(), userNode, CancellationToken.None])!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(durableChanged, Is.True);
            Assert.That(handler.TryReadPayload(attachment, out var payload), Is.True);
            Assert.That(payload?.Content, Is.EqualTo("prepared:deepwiki"));
            Assert.That(attachment.FallbackPrompt, Is.EqualTo("Prepared deepwiki"));
        }
    }

    internal static IModContext CreateModContext(string modId)
    {
        var context = Substitute.For<IModContext>();
        context.ModId.Returns(modId);
        context.Stopping.Returns(CancellationToken.None);
        context.StopReason.Returns((ModStopReason?)null);
        return context;
    }

    private static IDynamicLocaleKey CreateCollectibleLocaleKey()
    {
        var assemblyName = new AssemblyName("CollectibleLocaleKeyProbe");
        var assembly = AssemblyBuilder.DefineDynamicAssembly(assemblyName, AssemblyBuilderAccess.RunAndCollect);
        var module = assembly.DefineDynamicModule("Main");
        var type = module.DefineType("CollectibleLocaleKey", TypeAttributes.Public | TypeAttributes.Sealed, typeof(object), [typeof(IDynamicLocaleKey)]);
        var subscribeMethod = type.DefineMethod(
            "Subscribe",
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
            typeof(IDisposable),
            [typeof(IObserver<object?>)]);
        var il = subscribeMethod.GetILGenerator();
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
        type.DefineMethodOverride(subscribeMethod, typeof(IObservable<object?>).GetMethod(nameof(IObservable<>.Subscribe))!);
        var createdType = type.CreateType();
        Assert.That(createdType.Assembly.IsCollectible, Is.True);
        return (IDynamicLocaleKey)Activator.CreateInstance(createdType)!;
    }

    private sealed record SampleSkillPayload(string SkillId, string Content);

    private sealed class SampleSkillHandler : ModAttachmentHandler<SampleSkillPayload>
    {
        public override string LocalTypeId => "skill";

        public override int CurrentPayloadVersion => 2;

        protected override ValueTask PrepareAsync(
            ModAttachment attachment,
            SampleSkillPayload payload,
            ModAttachmentPrepareContext context,
            CancellationToken cancellationToken)
        {
            UpdatePayload(context, payload with { Content = $"prepared:{payload.SkillId}" });
            context.SetFallbackPrompt($"Prepared {payload.SkillId}");
            return ValueTask.CompletedTask;
        }

        protected override void BuildModelContent(ModAttachment attachment, SampleSkillPayload payload, IList<MEAI.AIContent> contents)
        {
            contents.Add(new MEAI.TextContent($"SKILL:{payload.SkillId}:{payload.Content}"));
        }

        protected override string GetSummaryText(ModAttachment attachment, SampleSkillPayload payload) =>
            $"Summary({payload.SkillId})";
    }

    private sealed class ThrowingAttachmentHandler : IModAttachmentHandler
    {
        public string LocalTypeId => "throw";

        public void BuildModelContent(ModAttachment attachment, IList<MEAI.AIContent> contents) =>
            throw new InvalidOperationException("boom");
    }
}

[NonParallelizable]
[TestFixture]
public sealed class ModAttachmentUiTests
{
    [AvaloniaTest]
    public async Task ModAttachmentContentHost_MountsDetachesDisposesAndReloadsCustomContent()
    {
        var locator = typeof(ServiceLocator).GetField("_serviceProvider", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(nameof(ServiceLocator));
        var previousProvider = locator.GetValue(null);
        var registry = new ModAttachmentRegistry();
        await using var provider = new ServiceCollection()
            .AddSingleton<IModAttachmentRegistry>(registry)
            .BuildServiceProvider();

        Window? window = null;
        try
        {
            locator.SetValue(null, provider);
            var modContext = ModAttachmentTests.CreateModContext("author.slash");
            var handler = new DisposableControlHandler();
            var registration = registry.Register(modContext, handler);
            var attachment = new ModAttachment(
                new DirectLocaleKey("Fallback Skill"),
                "author.slash:ui",
                TablerIconKind.Sparkles);

            var itemsControl = new ChatAttachmentItemsControl
            {
                ItemsSource = new[] { attachment }
            };
            var application = Application.Current ?? throw new InvalidOperationException("The test application is not initialized.");
            if (!application.Styles.OfType<ShadTheme>().Any())
            {
                application.Styles.Add(new ShadTheme());
            }

            window = new Window { Width = 400, Height = 200 };
            window.Resources.MergedDictionaries.Add(
                (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://Everywhere.Core/Assets/Resources.axaml")));
            window.Resources.MergedDictionaries.Add(
                (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://Everywhere.Core/Views/Chat/ChatAttachmentItemsControl.axaml")));
            window.Content = itemsControl;
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var host = itemsControl.GetVisualDescendants().OfType<ModAttachmentContentHost>().Single();
            var firstControl = host.Child as DisposableTestControl;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstControl, Is.Not.Null);
                Assert.That(firstControl!.Text, Is.EqualTo("Custom:readonly=True"));
            }

            await registration.DisposeAsync();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstControl.IsDisposed, Is.True);
                Assert.That(firstControl.WasDetached, Is.True);
                Assert.That(host.Child, Is.SameAs(host.FallbackContent));
            }

            await using var reloaded = registry.Register(modContext, handler);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.That(host.Child, Is.TypeOf<DisposableTestControl>());
        }
        finally
        {
            window?.Close();
            locator.SetValue(null, previousProvider);
        }
    }

    private sealed class DisposableControlHandler : IModAttachmentHandler
    {
        public string LocalTypeId => "ui";

        public Control CreateContent(ModAttachment attachment, ModAttachmentViewContext viewContext) =>
            new DisposableTestControl { Text = $"Custom:readonly={viewContext.IsReadOnly}" };
    }

    private sealed class DisposableTestControl : TextBlock, IDisposable
    {
        public bool IsDisposed { get; private set; }

        public bool WasDetached { get; private set; }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            WasDetached = true;
            base.OnDetachedFromVisualTree(e);
        }

        public void Dispose() => IsDisposed = true;
    }
}
