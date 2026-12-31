using System.Reactive.Disposables;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Everywhere.AI;
using Everywhere.AI.Prompts;
using Everywhere.Authentication;
using Everywhere.Automation;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Cloud;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Core.Tests.Harness;
using Everywhere.Core.Tests.Statistics;
using Everywhere.Harness;
using Everywhere.Interop;
using Everywhere.ProcessIsolation.Automation;
using Everywhere.Skills;
using Everywhere.Statistics;
using Everywhere.Storage;
using Everywhere.StrategyEngine;
using Everywhere.TextSelection;
using Everywhere.ViewModels;
using MessagePack;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using MEAI = Microsoft.Extensions.AI;

namespace Everywhere.Core.Tests.Chat;

public sealed class ChatPerConversationAssistantTests
{
    [Test]
    public void ResolveCustomAssistant_WhenIdMatchesMissingOrEmpty_FallsBackToGlobalDefault()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        using var _ = services;
        var settings = new Settings(services);
        var defaultAssistant = CreateAssistant("Default", "default-model");
        var codingAssistant = CreateAssistant("Coding", "coding-model");
        settings.Model.CustomAssistants.Add(defaultAssistant);
        settings.Model.CustomAssistants.Add(codingAssistant);
        settings.Model.SelectedCustomAssistant = defaultAssistant;

        Assert.Multiple(() =>
        {
            Assert.That(settings.Model.ResolveCustomAssistant(codingAssistant.Id), Is.SameAs(codingAssistant));
            Assert.That(settings.Model.ResolveCustomAssistant(null), Is.SameAs(defaultAssistant));
            Assert.That(settings.Model.ResolveCustomAssistant(Guid.Empty), Is.SameAs(defaultAssistant));
            Assert.That(settings.Model.ResolveCustomAssistant(Guid.NewGuid()), Is.SameAs(defaultAssistant));
        });
    }

    [Test]
    public async Task CustomAssistantId_WhenSavedUpdatedAndMerged_StaysLocalAndExcludedFromCloudSync()
    {
        using var files = ChatTestDatabase.Create();
        var storage = new ChatTurnStorage(files.Factory) { SyncAccountId = "account-a" };
        await using (var db = files.Factory.CreateDbContext())
        {
            await new ChatSyncStateStore(db).EnrollAsync("account-a", 1);
        }

        var firstAssistantId = Guid.NewGuid();
        var secondAssistantId = Guid.NewGuid();
        using var data = new ChatData();
        var chatId = data.Metadata.Id;
        var originalUpdatedAt = DateTimeOffset.UtcNow.AddDays(-2);
        var originalLastUserMessageAt = DateTimeOffset.UtcNow.AddDays(-1);
        data.StartTurn(new UserChatMessage("hello", []));
        data.Metadata.DateModified = originalUpdatedAt;
        data.Metadata.LastUserMessageAt = originalLastUserMessageAt;
        data.Metadata.SetCustomAssistantId(firstAssistantId);
        await storage.SaveDataAsync(data);

        await using (var db = files.Factory.CreateDbContext())
        {
            await db.SyncPending.Where(row => row.ChatId == chatId).ExecuteDeleteAsync();
        }

        // Saving a local assistant preference must not bump activity timestamps or enqueue sync changes.
        data.Metadata.SetCustomAssistantId(secondAssistantId);
        var write = ChatMetadataWrite.Capture(data.Metadata, out var changes);
        Assert.Multiple(() =>
        {
            Assert.That(changes.HasChanges, Is.True);
            Assert.That(changes.HasIndependentFields, Is.False);
            Assert.That(write.ChangedFields, Is.Empty);
            Assert.That(write.ShouldWriteCustomAssistant, Is.True);
        });
        await storage.SaveChatContextMetadataAsync(write);
        data.Metadata.Acknowledge(changes);

        await using (var db = files.Factory.CreateDbContext())
        {
            var saved = await db.Chats.AsNoTracking().SingleAsync(row => row.Id == chatId);
            var pendingFields = await db.SyncPending
                .Where(row => row.ChatId == chatId && row.Kind == ChatSyncRecordKind.Field)
                .ToListAsync();
            Assert.Multiple(() =>
            {
                Assert.That(saved.CustomAssistantId, Is.EqualTo(secondAssistantId));
                Assert.That(saved.UpdatedAt, Is.EqualTo(originalUpdatedAt));
                Assert.That(saved.LastUserMessageAt, Is.EqualTo(originalLastUserMessageAt));
                Assert.That(ChatMetadataMapper.ReadFields(saved).Keys, Does.Not.Contain("customAssistantId"));
                Assert.That(ChatMetadataMapper.ReadFields(saved).Keys, Does.Not.Contain("CustomAssistantId"));
                Assert.That(pendingFields, Is.Empty);
            });
        }

        // An incoming remote field update must leave the local-only CustomAssistantId intact.
        var head = new ChatSyncHead(chatId.ToString("D"), 2, ChatSyncLifecycle.Active, 1, ChatSyncAvailability.Available, 100);
        using var snapshot = CreateSnapshotWithTopic(head, sinceRevision: 0, "Remote topic", revision: 2);
        await storage.MergeSnapshotAsync("account-a", snapshot, new HashSet<Guid>(), shouldDiscardSubmission: false, CancellationToken.None);

        await using (var db = files.Factory.CreateDbContext())
        {
            var merged = await db.Chats.AsNoTracking().SingleAsync(row => row.Id == chatId);
            Assert.Multiple(() =>
            {
                Assert.That(merged.Topic, Is.EqualTo("Remote topic"));
                Assert.That(merged.CustomAssistantId, Is.EqualTo(secondAssistantId));
            });
        }

        var loaded = await storage.LoadContextAsync(chatId);
        await using var _ = loaded;
        Assert.That(loaded.Data.Metadata.CustomAssistantId, Is.EqualTo(secondAssistantId));
    }

    [AvaloniaTest]
    public async Task SelectedCustomAssistant_WhenSwitchingChatsAndDeletingBoundAssistant_IsolatesExistingChatsAndUpdatesFallback()
    {
        using var files = ChatTestDatabase.Create();
        var storage = new ChatTurnStorage(files.Factory);
        using var lifetime = new CompositeDisposable();
        var services = new ServiceCollection().BuildServiceProvider();
        lifetime.Add(services);
        var settings = new Settings(services);
        var assistantA = CreateAssistant("Alpha", "model-a");
        var assistantB = CreateAssistant("Beta", "model-b");
        var assistantC = CreateAssistant("Gamma", "model-c");
        settings.Model.CustomAssistants.Add(assistantA);
        settings.Model.CustomAssistants.Add(assistantB);
        settings.Model.CustomAssistants.Add(assistantC);
        settings.Model.SelectedCustomAssistant = assistantA;

        await using var manager = CreateManager(storage);
        var viewModel = CreateViewModel(services, settings, manager, Substitute.For<IChatService>(), lifetime);
        Dispatcher.UIThread.RunJobs();

        // Changing selection on a blank new chat updates the global default without pinning the draft.
        var blankDraft = manager.Current;
        Assert.That(viewModel.SelectedCustomAssistant, Is.SameAs(assistantA));
        viewModel.SelectedCustomAssistant = assistantB;
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(settings.Model.SelectedCustomAssistant, Is.SameAs(assistantB));
            Assert.That(blankDraft.Data.Metadata.CustomAssistantId, Is.Null);
        });

        // Start two existing chats and switch the first chat independently.
        var chat1 = blankDraft;
        await chat1.DispatchAsync(() => chat1.Data.StartTurn(new UserChatMessage("first", [])));
        await manager.FlushPendingSavesAsync();

        var chat2 = manager.CreateChat(isTemporary: false);
        await chat2.DispatchAsync(() => chat2.Data.StartTurn(new UserChatMessage("second", [])));
        await manager.FlushPendingSavesAsync();

        Dispatcher.UIThread.RunJobs();
        viewModel.SelectedCustomAssistant = assistantC;
        await WaitUntilAsync(() => chat2.Data.Metadata.CustomAssistantId == assistantC.Id);
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(settings.Model.SelectedCustomAssistant, Is.SameAs(assistantB));
            Assert.That(chat2.Data.Metadata.CustomAssistantId, Is.EqualTo(assistantC.Id));
            Assert.That(chat1.Data.Metadata.CustomAssistantId, Is.Null);
        });

        // Switching back to chat1 shows global default B; returning to chat2 restores C.
        manager.CurrentMetadata = chat1.Data.Metadata;
        await WaitUntilAsync(() => ReferenceEquals(manager.Current, chat1));
        Dispatcher.UIThread.RunJobs();
        Assert.That(viewModel.SelectedCustomAssistant, Is.SameAs(assistantB));

        manager.CurrentMetadata = chat2.Data.Metadata;
        await WaitUntilAsync(() => ReferenceEquals(manager.Current, chat2));
        Dispatcher.UIThread.RunJobs();
        Assert.That(viewModel.SelectedCustomAssistant, Is.SameAs(assistantC));

        // Reopening chat2 from storage in a fresh manager/ViewModel restores assistant C.
        await manager.FlushPendingSavesAsync();
        await using (var reopenedManager = CreateManager(storage))
        {
            using var reopenedLifetime = new CompositeDisposable();
            var reopenedViewModel = CreateViewModel(services, settings, reopenedManager, Substitute.For<IChatService>(), reopenedLifetime);
            var page = await storage.ReadHistoryPageAsync(10);
            var reopenedMetadata = page.Items.Single(item => item.Id == chat2.Data.Metadata.Id);
            var reopenedChat = await reopenedManager.LoadChatContextAsync(reopenedMetadata);
            Assert.That(reopenedChat, Is.Not.Null);
            reopenedManager.CurrentMetadata = reopenedMetadata;
            await WaitUntilAsync(() => ReferenceEquals(reopenedManager.Current, reopenedChat));
            Dispatcher.UIThread.RunJobs();
            Assert.That(reopenedViewModel.SelectedCustomAssistant, Is.SameAs(assistantC));
        }

        // Deleting the non-default assistant bound to chat2 must fall back to global default B.
        settings.Model.CustomAssistants.Remove(assistantC);
        Dispatcher.UIThread.RunJobs();
        Assert.That(viewModel.SelectedCustomAssistant, Is.SameAs(assistantB));
    }

    [AvaloniaTest]
    public async Task SendTextSelectionMessageAsync_WhenAssistantSpecified_LocksAssistantOnNewChatWithoutChangingDefault()
    {
        using var files = ChatTestDatabase.Create();
        var storage = new ChatTurnStorage(files.Factory);
        using var lifetime = new CompositeDisposable();
        var services = new ServiceCollection().BuildServiceProvider();
        lifetime.Add(services);
        var settings = new Settings(services);
        settings.ChatWindow.AutomaticallyGenerateTitle = false;
        settings.TextSelection.ShouldStartToolbarChatsAsTemporary = false;
        var assistantA = CreateAssistant("Alpha", "model-a");
        var assistantB = CreateAssistant("Beta", "model-b");
        settings.Model.CustomAssistants.Add(assistantA);
        settings.Model.CustomAssistants.Add(assistantB);
        settings.Model.SelectedCustomAssistant = assistantA;

        var usedAssistantIds = new List<Guid>();
        await using var manager = CreateManager(storage);
        var chatService = CreateChatService(services, settings, manager, usedAssistantIds, lifetime);
        var viewModel = CreateViewModel(services, settings, manager, chatService, lifetime);
        Dispatcher.UIThread.RunJobs();

        Assert.That(await viewModel.SendTextSelectionMessageAsync(new UserChatMessage("selected text", []), assistantB), Is.True);
        var createdChat = manager.Current;
        await WaitForInvocationsAndIdleAsync(createdChat, usedAssistantIds, expectedCount: 1);
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(createdChat.Data.Metadata.CustomAssistantId, Is.EqualTo(assistantB.Id));
            Assert.That(viewModel.SelectedCustomAssistant, Is.SameAs(assistantB));
            Assert.That(settings.Model.SelectedCustomAssistant, Is.SameAs(assistantA));
            Assert.That(usedAssistantIds, Is.EqualTo(new[] { assistantB.Id }));
        });
    }

    [AvaloniaTest]
    public async Task ChatService_WhenGlobalDefaultChangesAfterSend_KeepsBoundAssistantForFollowUpOperations()
    {
        using var files = ChatTestDatabase.Create();
        var storage = new ChatTurnStorage(files.Factory);
        using var lifetime = new CompositeDisposable();
        var services = new ServiceCollection().BuildServiceProvider();
        lifetime.Add(services);
        var settings = new Settings(services);
        settings.ChatWindow.AutomaticallyGenerateTitle = false;
        var assistantA = CreateAssistant("Alpha", "model-a");
        var assistantB = CreateAssistant("Beta", "model-b");
        settings.Model.CustomAssistants.Add(assistantA);
        settings.Model.CustomAssistants.Add(assistantB);
        settings.Model.SelectedCustomAssistant = assistantA;

        var usedAssistantIds = new List<Guid>();
        await using var manager = CreateManager(storage);
        var chatService = CreateChatService(services, settings, manager, usedAssistantIds, lifetime);

        var context = manager.Current;
        Assert.That(await chatService.SendMessageAsync(context, new UserChatMessage("first", []), assistantA), Is.True);
        await WaitForInvocationsAndIdleAsync(context, usedAssistantIds, expectedCount: 1);
        Assert.That(context.Data.Metadata.CustomAssistantId, Is.EqualTo(assistantA.Id));

        // Change global default after the first turn; all subsequent operations on this chat stay on assistantA.
        settings.Model.SelectedCustomAssistant = assistantB;

        var firstAssistantNode = context.Data.SelectedNodes.Last(node => node.Message is AssistantChatMessage);
        chatService.Retry(context, firstAssistantNode);
        await WaitForInvocationsAndIdleAsync(context, usedAssistantIds, expectedCount: 2);

        var retryAssistantNode = context.Data.SelectedNodes.Last(node => node.Message is AssistantChatMessage);
        chatService.Continue(context, retryAssistantNode);
        await WaitForInvocationsAndIdleAsync(context, usedAssistantIds, expectedCount: 3);

        var turnStartNode = context.Data.SelectedTurns.Single().UserNode;
        Assert.That(await chatService.EditAsync(context, turnStartNode, new UserChatMessage("edited", [])), Is.True);
        await WaitForInvocationsAndIdleAsync(context, usedAssistantIds, expectedCount: 4);

        var canceledNode = await context.DispatchAsync(() => context.Data.Append(new AssistantChatMessage { IsCanceled = true }));
        Assert.That(canceledNode.Message, Is.TypeOf<AssistantChatMessage>());
        chatService.Resume(context);
        await WaitForInvocationsAndIdleAsync(context, usedAssistantIds, expectedCount: 5);

        context.PendingInputs.EnqueueJobResult(
            new ChatBackgroundJobNotification("job-1", "test_tool", "Job", true, "done", null, DateTimeOffset.UtcNow),
            context.HardCancelEpoch);
        context.RequestDrain();
        await WaitForInvocationsAndIdleAsync(context, usedAssistantIds, expectedCount: 6);

        lock (usedAssistantIds)
        {
            Assert.That(usedAssistantIds, Is.EqualTo(Enumerable.Repeat(assistantA.Id, 6).ToArray()));
        }
    }

    private static CustomAssistant CreateAssistant(string name, string modelId) => new()
    {
        Name = name,
        Configuration = new AdvancedAssistantConfiguration
        {
            Schema = ModelProviderSchema.OpenAI,
            Endpoint = "https://fixture.invalid/v1",
            ModelId = modelId,
            InputModalities = Modalities.Text
        }
    };

    private static ChatService CreateChatService(
        IServiceProvider services,
        Settings settings,
        IChatContextManager manager,
        List<Guid> usedAssistantIds,
        CompositeDisposable lifetime)
    {
        var modelFactory = Substitute.For<IModelSessionFactory>();
        modelFactory.Create(Arg.Any<Assistant>()).Returns(call =>
        {
            var assistant = call.ArgAt<Assistant>(0);
            lock (usedAssistantIds)
            {
                usedAssistantIds.Add(((CustomAssistant)assistant).Id);
            }

            return new StubModelSession(assistant.Configuration);
        });

        var promptService = Substitute.For<IPromptService>();
        promptService.DefaultPrompt.Returns(new PromptDefinition(Guid.Empty, null, "Test prompt.", IsBuiltIn: true));
        promptService.GetPromptAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<PromptDefinition?>(null));

        var skillProvider = Substitute.For<ISkillPromptProvider>();
        skillProvider.GetPrompt(Arg.Any<ToolCallStatus>()).Returns(string.Empty);

        var visual = new ChatVisualService(new ImageViewRecoveryTests.UnusedHostConnectionSource());
        lifetime.Add(visual);
        return new ChatService(
            manager,
            Substitute.For<IChatPluginManager>(),
            modelFactory,
            new AssistantSpecializationResolver(
                new AssistantCatalog(
                    Substitute.For<IPresetModelProvider>(),
                    Substitute.For<IOfficialModelProvider>(),
                    new AuthenticationProviderRegistry()),
                settings),
            Substitute.For<IBlobStorage>(),
            settings,
            promptService,
            skillProvider,
            new ModAttachmentRegistry(),
            new ChatToolRulesetRegistry(),
            Substitute.For<IStatisticsRecorder>(),
            visual,
            Substitute.For<IVisualContextScanEffect>(),
            services,
            NullLogger<ChatService>.Instance);
    }

    private static ChatContextManager CreateManager(IChatContextStorage storage)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        return new ChatContextManager(
            new Settings(services),
            storage,
            new PersistentState(new InMemoryKeyValueStorage()),
            NullLogger<ChatContextManager>.Instance);
    }

    private static ChatWindowViewModel CreateViewModel(
        IServiceProvider services,
        Settings settings,
        IChatContextManager manager,
        IChatService chatService,
        CompositeDisposable lifetime)
    {
        var strategies = Substitute.For<IStrategyEngine>();
        strategies.Registry.Returns(new StrategyRegistry([]));
        var actions = new TextSelectionToolbarActionsManager(settings, strategies);
        lifetime.Add(actions);
        var catalog = new AssistantCatalog(
            Substitute.For<IPresetModelProvider>(),
            Substitute.For<IOfficialModelProvider>(),
            new AuthenticationProviderRegistry());
        var resolver = new AssistantSpecializationResolver(catalog, settings);
        var toolbar = new TextSelectionToolbarService(
            services,
            settings,
            resolver,
            Substitute.For<IOverlayInputWatcher>(),
            Substitute.For<IWindowHelper>(),
            actions,
            NullLogger<TextSelectionToolbarService>.Instance);
        lifetime.Add(toolbar);
        var visual = new ChatVisualService(new ImageViewRecoveryTests.UnusedHostConnectionSource());
        lifetime.Add(visual);
        var viewModel = new ChatWindowViewModel(
            settings,
            new PersistentState(new InMemoryKeyValueStorage()),
            manager,
            Substitute.For<ISoftwareUpdater>(),
            chatService,
            Substitute.For<IScreenSelectionService>(),
            Substitute.For<IBlobStorage>(),
            strategies,
            Substitute.For<IChatPluginManager>(),
            visual,
            toolbar,
            NullLogger<ChatWindowViewModel>.Instance);
        lifetime.Add(viewModel);
        return viewModel;
    }

    private static ChatSyncDownloadedSnapshot CreateSnapshotWithTopic(ChatSyncHead head, long sinceRevision, string topic, long revision)
    {
        var snapshot = Activator.CreateInstance(
                typeof(ChatSyncDownloadedSnapshot),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                args: [head, sinceRevision],
                culture: null) as ChatSyncDownloadedSnapshot
            ?? throw new AssertionException("Missing ChatSyncDownloadedSnapshot constructor.");
        var streamField = typeof(ChatSyncDownloadedSnapshot).GetField("_stream", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new AssertionException("Missing _stream field on ChatSyncDownloadedSnapshot.");
        var stream = streamField.GetValue(snapshot) as FileStream
            ?? throw new AssertionException("Missing snapshot stream.");
        var part = new ChatSyncSnapshotPart(
            new ChatSyncSnapshotEntry
            {
                Type = ChatSyncRecordKind.Field,
                Name = ChatMetadataFields.Topic.Key,
                Revision = revision
            },
            ChatMetadataFields.Topic.Serialize(topic),
            IsComplete: true);
        var bytes = MessagePackSerializer.Serialize(part);
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(bytes.Length);
        writer.Write(bytes);
        writer.Flush();
        return snapshot;
    }

    private static async Task WaitForInvocationsAndIdleAsync(RootChatContext context, List<Guid> usedAssistantIds, int expectedCount)
    {
        await WaitUntilAsync(() =>
        {
            lock (usedAssistantIds)
            {
                return usedAssistantIds.Count >= expectedCount && !context.IsBusy;
            }
        });
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (DateTimeOffset.UtcNow >= deadline)
            {
                Assert.Fail("Timed out waiting for expected condition.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class StubModelSession(AssistantConfiguration configuration)
        : ModelSession(configuration, new ModelConnection(ModelProviderSchema.OpenAI, "https://fixture.invalid/v1", null, new HttpClient(), null, 0))
    {
        public override MEAI.IChatClient ChatClient { get; } = new StubChatClient();

        public override string Dialect => "openai";
    }

    private sealed class StubChatClient : MEAI.IChatClient
    {
        public Task<MEAI.ChatResponse> GetResponseAsync(
            IEnumerable<MEAI.ChatMessage> messages,
            MEAI.ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new MEAI.ChatResponse(new MEAI.ChatMessage(MEAI.ChatRole.Assistant, "ok")));

        public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<MEAI.ChatMessage> messages,
            MEAI.ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new MEAI.ChatResponseUpdate(MEAI.ChatRole.Assistant, "ok")
            {
                FinishReason = MEAI.ChatFinishReason.Stop
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
