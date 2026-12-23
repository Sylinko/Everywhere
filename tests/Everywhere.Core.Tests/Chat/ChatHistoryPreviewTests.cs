using Avalonia.Headless.NUnit;
using Everywhere.Chat;
using Everywhere.Cloud;
using Everywhere.Configuration;
using Everywhere.Core.Tests.Statistics;
using Everywhere.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Everywhere.Core.Tests.Chat;

public sealed class ChatHistoryPreviewTests
{
    [Test]
    public async Task ReadLastTurnPreviewAsync_WhenConversationHasBranchesAndMultipleTurns_ReturnsSelectedLastTurn()
    {
        using var files = ChatTestDatabase.Create();
        var storage = new ChatTurnStorage(files.Factory);

        using var data = new ChatData();
        data.StartTurn(new UserChatMessage("first question", []));
        var firstAssistant = new AssistantChatMessage();
        firstAssistant.AddSpan(new AssistantChatMessageTextSpan("first answer"));
        data.Append(firstAssistant);

        var lastUserNode = data.StartTurn(new UserChatMessage("**second** question", []));
        var unselectedAssistant = new AssistantChatMessage();
        unselectedAssistant.AddSpan(new AssistantChatMessageTextSpan("unselected branch"));
        data.Append(lastUserNode, unselectedAssistant, shouldSelectChild: false);

        var selectedAssistant = new AssistantChatMessage();
        selectedAssistant.AddSpan(new AssistantChatMessageTextSpan("selected `answer`"));
        data.Append(lastUserNode, selectedAssistant, shouldSelectChild: true);

        await storage.SaveDataAsync(data);

        var preview = await storage.ReadLastTurnPreviewAsync(data.Metadata.Id);
        Assert.That(preview, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(preview.Question, Is.EqualTo("second question"));
            Assert.That(preview.Answer, Is.EqualTo("selected answer"));
            Assert.That(preview.Status, Is.Null);
            Assert.That(preview.IsError, Is.False);
        }

        using var empty = new ChatData();
        empty.StartTurn(new UserChatMessage("temporary root", []));
        empty.SelectChild(empty.RootNode, null);
        await storage.SaveDataAsync(empty);

        Assert.That(await storage.ReadLastTurnPreviewAsync(empty.Metadata.Id), Is.Null);
    }

    [AvaloniaTest]
    public async Task GetLastTurnPreviewAsync_PrefersLiveMemoryAndCachesColdRead()
    {
        using var files = ChatTestDatabase.Create();
        var inner = new ChatTurnStorage(files.Factory);
        var storage = new CountingPreviewStorage(inner);
        await using var manager = CreateManager(storage);

        using var saved = new ChatData();
        saved.StartTurn(new UserChatMessage("cold question", []));
        var savedAssistant = new AssistantChatMessage();
        savedAssistant.AddSpan(new AssistantChatMessageTextSpan("cold answer"));
        saved.Append(savedAssistant);
        await inner.SaveDataAsync(saved);

        var metadata = new ChatMetadata(saved.Metadata.Id, saved.Metadata.DateCreated, saved.Metadata.DateModified, "Cold")
        {
            IsPersisted = true
        };

        Assert.That(manager.TryGetLastTurnPreview(metadata, out _), Is.False);
        var first = await manager.GetLastTurnPreviewAsync(metadata);
        Assert.That(storage.PreviewReadCount, Is.EqualTo(1));
        Assert.That(first?.Answer, Is.EqualTo("cold answer"));

        Assert.That(manager.TryGetLastTurnPreview(metadata, out var cached), Is.True);
        Assert.That(cached?.Answer, Is.EqualTo("cold answer"));
        Assert.That(storage.PreviewReadCount, Is.EqualTo(1));

        // Bumping DateModified invalidates the cached cold preview.
        metadata.DateModified = metadata.DateModified.AddSeconds(5);
        Assert.That(manager.TryGetLastTurnPreview(metadata, out _), Is.False);
        await manager.GetLastTurnPreviewAsync(metadata);
        Assert.That(storage.PreviewReadCount, Is.EqualTo(2));

        // Live in-memory conversations are served immediately without hitting storage.
        var live = manager.CreateChat(isTemporary: false);
        await live.DispatchAsync(() =>
        {
            live.Data.StartTurn(new UserChatMessage("live question", []));
            var liveAssistant = new AssistantChatMessage();
            liveAssistant.AddSpan(new AssistantChatMessageTextSpan("live answer"));
            live.Data.Append(liveAssistant);
        });

        Assert.That(manager.TryGetLastTurnPreview(live.Data.Metadata, out var livePreview), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(livePreview?.Question, Is.EqualTo("live question"));
            Assert.That(livePreview?.Answer, Is.EqualTo("live answer"));
            Assert.That(storage.PreviewReadCount, Is.EqualTo(2));
        }
    }

    [AvaloniaTest]
    public async Task GetLastTurnPreviewAsync_WhenCalledConcurrentlyForSameChat_DeduplicatesStorageRead()
    {
        using var files = ChatTestDatabase.Create();
        var inner = new ChatTurnStorage(files.Factory);
        var storage = new CountingPreviewStorage(inner);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.OnReadLastTurnPreviewAsync = async (chatId, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return await inner.ReadLastTurnPreviewAsync(chatId, token);
        };
        await using var manager = CreateManager(storage);

        using var saved = new ChatData();
        saved.StartTurn(new UserChatMessage("shared question", []));
        var savedAssistant = new AssistantChatMessage();
        savedAssistant.AddSpan(new AssistantChatMessageTextSpan("shared answer"));
        saved.Append(savedAssistant);
        await inner.SaveDataAsync(saved);

        var metadata = new ChatMetadata(saved.Metadata.Id, saved.Metadata.DateCreated, saved.Metadata.DateModified, "Shared")
        {
            IsPersisted = true
        };

        var firstTask = manager.GetLastTurnPreviewAsync(metadata);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondTask = manager.GetLastTurnPreviewAsync(metadata);
        release.SetResult();

        var results = await Task.WhenAll(firstTask, secondTask);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(storage.PreviewReadCount, Is.EqualTo(1));
            Assert.That(results[0]?.Answer, Is.EqualTo("shared answer"));
            Assert.That(results[1]?.Answer, Is.EqualTo("shared answer"));
        }
    }

    [AvaloniaTest]
    public async Task InitializeAsync_PreloadsInitialHistoryPageWithoutMaterializingEmptyDraft()
    {
        using var files = ChatTestDatabase.Create();
        var storage = new ChatTurnStorage(files.Factory);

        using var existing = new ChatData();
        existing.Metadata.Rename("Existing chat");
        existing.StartTurn(new UserChatMessage("hello", []));
        await storage.SaveDataAsync(existing);

        var draftId = Guid.CreateVersion7();
        await storage.SaveInputAsync(
            draftId,
            ChatInputWrite.Capture(new ChatInputState(draftId) { Draft = { Text = "unsent draft" } }, new ChatPendingInputQueue(draftId)) with
            {
                IsNewChatDraft = true
            },
            CancellationToken.None);

        await using var manager = CreateManager(storage);
        await manager.InitializeAsync(CancellationToken.None);

        var loaded = manager.AllHistory.SelectMany(section => section.Items).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded.Select(item => item.Id), Is.EqualTo(new[] { existing.Metadata.Id }));
            Assert.That(manager.Current.Data.Metadata.Id, Is.EqualTo(draftId));
            Assert.That(manager.Current.Input.Draft.Text, Is.EqualTo("unsent draft"));
        }
    }

    private static ChatContextManager CreateManager(IChatContextStorage storage) =>
        new(
            new Settings(new ServiceCollection().BuildServiceProvider()),
            storage,
            new PersistentState(new InMemoryKeyValueStorage()),
            NullLogger<ChatContextManager>.Instance);

    private sealed class CountingPreviewStorage(IChatContextStorage inner) : IChatContextStorage
    {
        public int PreviewReadCount => Volatile.Read(ref _previewReadCount);

        public Func<Guid, CancellationToken, Task<ChatTurnPreviewSnapshot?>>? OnReadLastTurnPreviewAsync { get; set; }

        private int _previewReadCount;

        public Task<ChatTurnPreviewSnapshot?> ReadLastTurnPreviewAsync(
            Guid chatId,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _previewReadCount);
            return OnReadLastTurnPreviewAsync is { } interceptor
                ? interceptor(chatId, cancellationToken)
                : inner.ReadLastTurnPreviewAsync(chatId, cancellationToken);
        }

        public Task<ChatInputSnapshot?> ReadInputAsync(Guid chatId, CancellationToken cancellationToken) =>
            inner.ReadInputAsync(chatId, cancellationToken);

        public Task<bool> SaveInputAsync(Guid chatId, ChatInputWrite input, CancellationToken cancellationToken) =>
            inner.SaveInputAsync(chatId, input, cancellationToken);

        public Task<StoredChatInput?> ReadNewChatInputAsync(CancellationToken cancellationToken) =>
            inner.ReadNewChatInputAsync(cancellationToken);

        public Task FreezeUploadAsync(string accountId, Guid chatId, bool isStable, CancellationToken cancellationToken) =>
            inner.FreezeUploadAsync(accountId, chatId, isStable, cancellationToken);

        public Task<ReceivedChatCommit?> MergeSnapshotAsync(
            string accountId,
            ChatSyncDownloadedSnapshot download,
            IReadOnlySet<Guid> loadedNodes,
            bool shouldDiscardSubmission,
            CancellationToken cancellationToken) =>
            inner.MergeSnapshotAsync(accountId, download, loadedNodes, shouldDiscardSubmission, cancellationToken);

        public Task ApplyClearedHeadAsync(string accountId, ChatSyncHead head, CancellationToken cancellationToken) =>
            inner.ApplyClearedHeadAsync(accountId, head, cancellationToken);

        public Task<DateTimeOffset> ArchiveAsync(Guid chatId, CancellationToken cancellationToken = default) =>
            inner.ArchiveAsync(chatId, cancellationToken);

        public Task RestoreAsync(Guid chatId, CancellationToken cancellationToken = default) =>
            inner.RestoreAsync(chatId, cancellationToken);

        public Task DeletePermanentlyAsync(Guid chatId, CancellationToken cancellationToken = default) =>
            inner.DeletePermanentlyAsync(chatId, cancellationToken);

        public Task<ChatHistoryPage> ReadHistoryPageAsync(
            int take,
            ChatHistoryCursor? cursor = null,
            ChatHistoryView view = ChatHistoryView.Recent,
            CancellationToken cancellationToken = default) =>
            inner.ReadHistoryPageAsync(take, cursor, view, cancellationToken);

        public Task SetPinnedAsync(Guid chatId, bool isPinned, CancellationToken cancellationToken = default) =>
            inner.SetPinnedAsync(chatId, isPinned, cancellationToken);

        public Task<ChatData> GetChatContextAsync(ChatMetadata metadata, CancellationToken cancellationToken = default) =>
            inner.GetChatContextAsync(metadata, cancellationToken);

        public Task SaveChatContextAsync(ChatWriteBatch batch, CancellationToken cancellationToken = default) =>
            inner.SaveChatContextAsync(batch, cancellationToken);

        public Task SaveChatContextMetadataAsync(ChatMetadataWrite metadata, CancellationToken cancellationToken = default) =>
            inner.SaveChatContextMetadataAsync(metadata, cancellationToken);

        public Task<IReadOnlyDictionary<Guid, ChatMessage>> LoadMessagesAsync(
            Guid chatId,
            Guid? turnId,
            CancellationToken cancellationToken) =>
            inner.LoadMessagesAsync(chatId, turnId, cancellationToken);

        public Task<string> ReadUserTextAsync(
            Guid chatId,
            Guid nodeId,
            ChatMessageKind kind,
            CancellationToken cancellationToken) =>
            inner.ReadUserTextAsync(chatId, nodeId, kind, cancellationToken);
    }
}
