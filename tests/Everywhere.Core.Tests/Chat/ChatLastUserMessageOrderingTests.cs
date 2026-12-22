using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Everywhere.Chat;
using Everywhere.Cloud;
using Everywhere.Common;
using Everywhere.Core.Tests.Statistics;
using Everywhere.Database;
using Everywhere.Storage;
using MessagePack;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Everywhere.Core.Tests.Chat;

[TestFixture]
public sealed class ChatLastUserMessageOrderingTests
{
    [Test]
    public async Task ChatV2DbContext_ModelSnapshot_HasNoPendingModelChanges()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ChatV2DbContext>().UseSqlite(connection).Options;
        await using var db = new ChatV2DbContext(options);

        Assert.That(db.Database.HasPendingModelChanges(), Is.False);
    }

    [Test]
    public async Task AddLastUserMessageAtMigration_BackfillsFromUserNodesAndFallsBackToCreatedAt()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ChatV2DbContext>().UseSqlite(connection).Options;
        await using var db = new ChatV2DbContext(options);

        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261110122411_Initial");

        var baseTime = new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero);
        var activeChatId = Guid.CreateVersion7();
        var emptyChatId = Guid.CreateVersion7();
        var rootId = Guid.CreateVersion7();
        var userNodeId = Guid.CreateVersion7();
        var assistantNodeId = Guid.CreateVersion7();
        var userStrategyNodeId = Guid.CreateVersion7();

        var rootPayload = MessagePackSerializer.Serialize<ChatMessage>(new RootChatMessage());
        var userPayload = MessagePackSerializer.Serialize<ChatMessage>(new UserChatMessage("hi", []));
        var assistantPayload = MessagePackSerializer.Serialize<ChatMessage>(new AssistantChatMessage());

        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO "Chats" ("Id", "Topic", "CreatedAt", "UpdatedAt", "IsPinned", "IsTemporary", "IsSyncExcluded")
             VALUES ({activeChatId}, 'active', {baseTime.UtcTicks}, {baseTime.AddDays(5).UtcTicks}, 0, 0, 0);
             """);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO "Chats" ("Id", "Topic", "CreatedAt", "UpdatedAt", "IsPinned", "IsTemporary", "IsSyncExcluded")
             VALUES ({emptyChatId}, 'empty', {baseTime.AddDays(-2).UtcTicks}, {baseTime.AddDays(3).UtcTicks}, 0, 0, 0);
             """);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO "Nodes" ("ChatContextId", "Id", "ParentId", "TurnId", "ChoiceChildId", "MessageKind", "SummaryThroughNodeId", "Payload", "CreatedAt", "UpdatedAt")
             VALUES ({activeChatId}, {rootId}, NULL, NULL, NULL, {(int)ChatMessageKind.Root}, NULL, {rootPayload}, {baseTime.UtcTicks}, {baseTime.UtcTicks});
             """);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO "Nodes" ("ChatContextId", "Id", "ParentId", "TurnId", "ChoiceChildId", "MessageKind", "SummaryThroughNodeId", "Payload", "CreatedAt", "UpdatedAt")
             VALUES ({activeChatId}, {userNodeId}, {rootId}, {userNodeId}, NULL, {(int)ChatMessageKind.User}, NULL, {userPayload}, {baseTime.AddMinutes(5).UtcTicks}, {baseTime.AddMinutes(5).UtcTicks});
             """);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO "Nodes" ("ChatContextId", "Id", "ParentId", "TurnId", "ChoiceChildId", "MessageKind", "SummaryThroughNodeId", "Payload", "CreatedAt", "UpdatedAt")
             VALUES ({activeChatId}, {userStrategyNodeId}, {userNodeId}, {userStrategyNodeId}, NULL, {(int)ChatMessageKind.UserStrategy}, NULL, {userPayload}, {baseTime.AddDays(1).UtcTicks}, {baseTime.AddDays(1).UtcTicks});
             """);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO "Nodes" ("ChatContextId", "Id", "ParentId", "TurnId", "ChoiceChildId", "MessageKind", "SummaryThroughNodeId", "Payload", "CreatedAt", "UpdatedAt")
             VALUES ({activeChatId}, {assistantNodeId}, {userStrategyNodeId}, {userStrategyNodeId}, NULL, {(int)ChatMessageKind.Assistant}, NULL, {assistantPayload}, {baseTime.AddDays(5).UtcTicks}, {baseTime.AddDays(5).UtcTicks});
             """);

        await migrator.MigrateAsync("20261222142000_AddLastUserMessageAt");

        var active = await db.Chats.AsNoTracking().SingleAsync(row => row.Id == activeChatId);
        var empty = await db.Chats.AsNoTracking().SingleAsync(row => row.Id == emptyChatId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(active.LastUserMessageAt, Is.EqualTo(baseTime.AddDays(1)));
            Assert.That(empty.LastUserMessageAt, Is.EqualTo(baseTime.AddDays(-2)));
        }
    }

    [Test]
    public async Task ChatV2StoreInitializer_PromotesExtensionDataLastUserMessageAt()
    {
        using var files = ChatTestDatabase.Create();
        var chatId = Guid.CreateVersion7();
        var newerLocalChatId = Guid.CreateVersion7();
        var createdAt = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var promotedAt = createdAt.AddHours(6);
        var stalePromotedAt = createdAt.AddHours(2);
        var newerLocalAt = createdAt.AddHours(8);
        var extensions = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [ChatMetadataFields.LastUserMessageAt.Key] = ChatMetadataFields.LastUserMessageAt.Serialize(promotedAt)
        };
        var staleExtensions = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [ChatMetadataFields.LastUserMessageAt.Key] = ChatMetadataFields.LastUserMessageAt.Serialize(stalePromotedAt)
        };

        await using (var db = files.Factory.CreateDbContext())
        {
            db.Chats.AddRange(
                new ChatV2Entity
                {
                    Id = chatId,
                    CreatedAt = createdAt,
                    UpdatedAt = createdAt.AddHours(1),
                    LastUserMessageAt = createdAt,
                    ExtensionData = MessagePackSerializer.Serialize(extensions)
                },
                new ChatV2Entity
                {
                    Id = newerLocalChatId,
                    CreatedAt = createdAt,
                    UpdatedAt = newerLocalAt,
                    LastUserMessageAt = newerLocalAt,
                    ExtensionData = MessagePackSerializer.Serialize(staleExtensions)
                });
            await db.SaveChangesAsync();
        }

        IAsyncInitializer initializer = new ChatV2StoreInitializer(files.Factory, legacyDatabasePath: null, NullLogger<ChatV2StoreInitializer>.Instance);
        await initializer.InitializeAsync(CancellationToken.None);

        await using var verified = files.Factory.CreateDbContext();
        var row = await verified.Chats.AsNoTracking().SingleAsync(chat => chat.Id == chatId);
        var newerLocalRow = await verified.Chats.AsNoTracking().SingleAsync(chat => chat.Id == newerLocalChatId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(row.LastUserMessageAt, Is.EqualTo(promotedAt));
            Assert.That(row.ExtensionData, Is.Null);
            Assert.That(newerLocalRow.LastUserMessageAt, Is.EqualTo(newerLocalAt));
            Assert.That(newerLocalRow.ExtensionData, Is.Null);
        }
    }

    [Test]
    public async Task ReadHistoryPage_OrdersByLastUserMessageAt_AndAssistantTouchDoesNotReorder()
    {
        using var files = ChatTestDatabase.Create();
        var storage = new ChatTurnStorage(files.Factory);
        var baseTime = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);

        using var olderUser = new ChatData(new ChatMetadata(Guid.CreateVersion7(), baseTime, baseTime.AddHours(10), "older-user", baseTime.AddMinutes(10)));
        olderUser.StartTurn(new UserChatMessage("first", []));
        olderUser.Metadata.DateModified = baseTime.AddHours(10);
        olderUser.Metadata.LastUserMessageAt = baseTime.AddMinutes(10);
        await storage.SaveDataAsync(olderUser);

        using var newerUser = new ChatData(new ChatMetadata(Guid.CreateVersion7(), baseTime, baseTime.AddMinutes(30), "newer-user", baseTime.AddMinutes(30)));
        newerUser.StartTurn(new UserChatMessage("second", []));
        newerUser.Metadata.DateModified = baseTime.AddMinutes(30);
        newerUser.Metadata.LastUserMessageAt = baseTime.AddMinutes(30);
        await storage.SaveDataAsync(newerUser);

        var initial = await storage.ReadHistoryPageAsync(10);
        Assert.That(initial.Items.Select(item => item.Id), Is.EqualTo([newerUser.Metadata.Id, olderUser.Metadata.Id]));

        var beforeTouch = olderUser.Metadata.LastUserMessageAt;
        olderUser.Metadata.Touch();
        Assert.That(olderUser.Metadata.LastUserMessageAt, Is.EqualTo(beforeTouch));
        await storage.SaveDataAsync(olderUser);

        var afterAssistantTouch = await storage.ReadHistoryPageAsync(10);
        Assert.That(afterAssistantTouch.Items.Select(item => item.Id), Is.EqualTo([newerUser.Metadata.Id, olderUser.Metadata.Id]));

        olderUser.Metadata.TouchUserMessage();
        await storage.SaveDataAsync(olderUser);

        var afterUserTouch = await storage.ReadHistoryPageAsync(10);
        Assert.That(afterUserTouch.Items.Select(item => item.Id), Is.EqualTo([olderUser.Metadata.Id, newerUser.Metadata.Id]));
    }

    [Test]
    public async Task MergeSnapshot_OldAndNewClientCompatibility_DerivesPreservesAdvancesAndApplies()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ChatV2DbContext>().UseSqlite(connection).Options;
        var factory = Substitute.For<IDbContextFactory<ChatV2DbContext>>();
        factory.CreateDbContextAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(new ChatV2DbContext(options)));
        await using (var db = new ChatV2DbContext(options))
        {
            await db.Database.MigrateAsync();
            await new ChatSyncStateStore(db).EnrollAsync("A", 1);
        }

        var storage = new ChatTurnStorage(factory) { SyncAccountId = "A" };
        var chatId = Guid.CreateVersion7();
        var rootId = Guid.CreateVersion7();
        var user1Id = Guid.CreateVersion7();
        var assistant1Id = Guid.CreateVersion7();
        var user2Id = Guid.CreateVersion7();
        var createdAt = new DateTimeOffset(2026, 8, 1, 9, 0, 0, TimeSpan.Zero);
        var user1At = createdAt.AddMinutes(5);
        var assistant1At = createdAt.AddHours(2);
        var user2At = createdAt.AddHours(4);
        var syncedNewerAt = createdAt.AddHours(6);

        var rootPayload = MessagePackSerializer.Serialize<ChatMessage>(new RootChatMessage());
        var userPayload = MessagePackSerializer.Serialize<ChatMessage>(new UserChatMessage("hello", []));
        var assistantPayload = MessagePackSerializer.Serialize<ChatMessage>(new AssistantChatMessage());

        // 1. Brand-new chat from an old client omitting "lastUserMessageAt" derives from user1At (not UtcNow).
        using (var initialSnapshot = await CreateSnapshotAsync(
                   chatId,
                   sinceRevision: 0,
                   revision: 1,
                   [
                       FieldEntry("createdAt", 1, ChatMetadataFields.CreatedAt.Serialize(createdAt)),
                       FieldEntry("updatedAt", 1, ChatMetadataFields.UpdatedAt.Serialize(assistant1At)),
                       NodeEntry(rootId, 1, null, null, ChatMessageKind.Root, createdAt, rootPayload),
                       NodeEntry(user1Id, 1, rootId, user1Id, ChatMessageKind.User, user1At, userPayload),
                       NodeEntry(assistant1Id, 1, user1Id, user1Id, ChatMessageKind.Assistant, assistant1At, assistantPayload)
                   ]))
        {
            await storage.MergeSnapshotAsync("A", initialSnapshot, new HashSet<Guid>(), false, CancellationToken.None);
        }

        await using (var db = new ChatV2DbContext(options))
        {
            var row = await db.Chats.AsNoTracking().SingleAsync(chat => chat.Id == chatId);
            Assert.That(row.LastUserMessageAt, Is.EqualTo(user1At));
            // Simulate a newer local LastUserMessageAt recorded by a new client (e.g. via Retry/Continue).
            row.LastUserMessageAt = createdAt.AddHours(3);
            db.Chats.Update(row);
            await db.SaveChangesAsync();
        }

        // 2. Old-client delta without "lastUserMessageAt" or newer user node must NOT regress local LastUserMessageAt.
        using (var assistantDelta = await CreateSnapshotAsync(
                   chatId,
                   sinceRevision: 1,
                   revision: 2,
                   [
                       FieldEntry("updatedAt", 2, ChatMetadataFields.UpdatedAt.Serialize(createdAt.AddHours(3.5)))
                   ]))
        {
            await storage.MergeSnapshotAsync("A", assistantDelta, new HashSet<Guid>(), false, CancellationToken.None);
        }

        await using (var db = new ChatV2DbContext(options))
        {
            var row = await db.Chats.AsNoTracking().SingleAsync(chat => chat.Id == chatId);
            Assert.That(row.LastUserMessageAt, Is.EqualTo(createdAt.AddHours(3)));
        }

        // 3. Old-client delta with a newer user node advances LastUserMessageAt to user2At.
        using (var userDelta = await CreateSnapshotAsync(
                   chatId,
                   sinceRevision: 2,
                   revision: 3,
                   [
                       NodeEntry(user2Id, 3, assistant1Id, user2Id, ChatMessageKind.User, user2At, userPayload),
                       FieldEntry("updatedAt", 3, ChatMetadataFields.UpdatedAt.Serialize(user2At))
                   ]))
        {
            await storage.MergeSnapshotAsync("A", userDelta, new HashSet<Guid>(), false, CancellationToken.None);
        }

        await using (var db = new ChatV2DbContext(options))
        {
            var row = await db.Chats.AsNoTracking().SingleAsync(chat => chat.Id == chatId);
            Assert.That(row.LastUserMessageAt, Is.EqualTo(user2At));
        }

        // 4. New-client delta carrying "lastUserMessageAt" applies the synced value directly.
        using (var newClientDelta = await CreateSnapshotAsync(
                   chatId,
                   sinceRevision: 3,
                   revision: 4,
                   [
                       FieldEntry(ChatMetadataFields.LastUserMessageAt.Key, 4, ChatMetadataFields.LastUserMessageAt.Serialize(syncedNewerAt))
                   ]))
        {
            await storage.MergeSnapshotAsync("A", newClientDelta, new HashSet<Guid>(), false, CancellationToken.None);
        }

        await using (var db = new ChatV2DbContext(options))
        {
            var row = await db.Chats.AsNoTracking().SingleAsync(chat => chat.Id == chatId);
            Assert.That(row.LastUserMessageAt, Is.EqualTo(syncedNewerAt));
        }
    }

    private static (ChatSyncSnapshotEntry Entry, byte[] Body) FieldEntry(string name, long revision, byte[] body) =>
        (new ChatSyncSnapshotEntry { Type = ChatSyncRecordKind.Field, Revision = revision, Name = name }, body);

    private static (ChatSyncSnapshotEntry Entry, byte[] Body) NodeEntry(
        Guid id,
        long revision,
        Guid? parentId,
        Guid? turnId,
        ChatMessageKind kind,
        DateTimeOffset createdAt,
        byte[] body) =>
        (new ChatSyncSnapshotEntry
        {
            Type = ChatSyncRecordKind.Node,
            Revision = revision,
            Id = id.ToString("D"),
            ParentId = parentId?.ToString("D"),
            TurnId = turnId?.ToString("D"),
            Kind = (int)kind,
            CreatedAt = createdAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
        }, body);

    private static async Task<ChatSyncDownloadedSnapshot> CreateSnapshotAsync(
        Guid chatId,
        long sinceRevision,
        long revision,
        IReadOnlyList<(ChatSyncSnapshotEntry Entry, byte[] Body)> entries)
    {
        var head = new ChatSyncHead(chatId.ToString("D"), revision, ChatSyncLifecycle.Active, 1, ChatSyncAvailability.Available, 0, 1);
        using var frames = new MemoryStream();
        AppendFrame(frames, new ChatSyncSnapshot(Guid.NewGuid().ToString("D"), head));
        foreach (var (entry, body) in entries)
        {
            AppendFrame(frames, new ChatSyncSnapshotPart(entry, body, true));
        }

        AppendFrame<ChatSyncSnapshotPart?>(frames, null);
        var streamBytes = frames.ToArray();
        using var http = new HttpClient(new SnapshotHandler(streamBytes));
        http.BaseAddress = new Uri("https://sync.test/");
        var transport = new ChatSyncTransport(http, "A", new ChatSyncCompatibility(2, 1, 1));
        return await ChatSyncDownloadedSnapshot.ReadAsync(transport, chatId, sinceRevision, CancellationToken.None);
    }

    private static void AppendFrame<T>(Stream stream, T value)
    {
        var payload = MessagePackSerializer.Serialize(value);
        var length = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(length, payload.Length);
        stream.Write(length);
        stream.Write(payload);
    }

    private sealed class SnapshotHandler(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body)
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.everywhere.snapshot-stream");
            return Task.FromResult(response);
        }
    }
}
