using Everywhere.Chat;
using Everywhere.Cloud;
using Everywhere.Storage;
using MessagePack;
using Microsoft.EntityFrameworkCore;
using ZLinq;

namespace Everywhere.Core.Tests.Chat;

partial class ChatSyncTransferTests
{
    [Test]
    public async Task Discover_WhenClientSupportsSubagents_AdvertisesDataGenerationWithoutChangingProtocolOrEnrollment()
    {
        using var http = CreateClient(new Handler((request, _) =>
        {
            Assert.That(request.Headers.GetValues("ew-sync-protocol").Single(), Is.EqualTo("2"));
            Assert.That(request.Headers.GetValues("ew-sync-generation").Single(), Is.EqualTo("1"));
            Assert.That(request.Headers.GetValues("ew-sync-data-generation").Single(), Is.EqualTo("4"));
            return Task.FromResult(Reply(new ChatSyncDiscovery([], 0, false)));
        }));
        var transport = new ChatSyncTransport(http, "A", ChatSyncProtocol.ClientCompatibility);
        await transport.DiscoverAsync(0, CancellationToken.None);
    }

    [TestCase(false, false, 1, 2)]
    [TestCase(true, false, 3, 3)]
    [TestCase(true, true, 4, 4)]
    public async Task FreezeUpload_WhenPublishingAndRepublishing_UsesHighestGenerationInGraph(
        bool hasSteer,
        bool hasSubagent,
        int initialGeneration,
        int republishGeneration)
    {
        await using var root = new RootChatContext(new ChatData(), null);
        var data = root.Data;
        var id = data.Metadata.Id;
        data.StartTurn(new UserChatMessage("question", []));
        if (hasSteer)
        {
            data.Append(new AssistantChatMessage());
            data.Append(new UserChatMessage("steer", []) { DeliveryMode = ChatInputDeliveryMode.Steer });
        }
        if (hasSubagent)
        {
            root.CreateSubagent("research").Data.StartTurn(new UserChatMessage("task", []));
        }

        var storage = await SaveSourceAsync(data);
        await storage.FreezeUploadAsync("A", id, true);
        await using var db = Open();
        var initial = MessagePackSerializer.Deserialize<ChatSyncUploadHeader>((await db.SyncSubmissions.AsNoTracking().SingleAsync()).Header);
        Assert.That(initial.RequiredDataGeneration, Is.EqualTo(initialGeneration));

        // No node is pending when the retained copy is republished after a remote clear.
        await new ChatSyncStateStore(db).AcknowledgeAsync("A", new ChatSyncCommitResult(initial.CommitId, 1, 100, 1024));
        var cleared = new ChatSyncHead(id.ToString("D"), 2, ChatSyncLifecycle.Active, 1, ChatSyncAvailability.Cleared, 0);
        await storage.ApplyClearedHeadAsync("A", cleared, CancellationToken.None);
        await storage.RequestRepublishAsync("A", id, 2, CancellationToken.None);
        await storage.FreezeUploadAsync("A", id, true);
        var republish = MessagePackSerializer.Deserialize<ChatSyncUploadHeader>((await db.SyncSubmissions.SingleAsync()).Header);
        Assert.That(republish.Action, Is.EqualTo(ChatSyncAction.Republish));
        Assert.That(republish.RequiredDataGeneration, Is.EqualTo(republishGeneration));
    }

    [TestCase(true, ChatSyncAction.Update, 4)]
    [TestCase(false, ChatSyncAction.Update, 1)]
    [TestCase(true, ChatSyncAction.Archive, 1)]
    public async Task FreezeUpload_WhenSubagentAddedToSyncedChat_RequiresGenerationFourOnlyWithItsNodes(
        bool isStable,
        ChatSyncAction action,
        int expectedGeneration)
    {
        using var data = new ChatData();
        data.StartTurn(new UserChatMessage("question", []));
        var id = data.Metadata.Id;
        var source = await SaveSourceAsync(data);
        await TransferAsync(source, id, async (destination, factory) =>
        {
            await using var root = await destination.LoadContextAsync(id);
            var child = root.CreateSubagent("research");
            child.Data.StartTurn(new UserChatMessage("task", []));
            await destination.SaveDataAsync(root.Data);
            await destination.SetPinnedAsync(id, true);
            if (action == ChatSyncAction.Archive)
            {
                await destination.ArchiveAsync(id);
            }

            await destination.FreezeUploadAsync("A", id, isStable);
            await using var db = await factory.CreateDbContextAsync();
            var header = MessagePackSerializer.Deserialize<ChatSyncUploadHeader>((await db.SyncSubmissions.SingleAsync()).Header);
            Assert.That(header.Action, Is.EqualTo(action));
            Assert.That(header.RequiredDataGeneration, Is.EqualTo(expectedGeneration));
            var bodies = await db.SyncParts.Select(part => part.Body).ToArrayAsync();
            var nodes = bodies.AsValueEnumerable()
                .Select(body => MessagePackSerializer.Deserialize<ChatSyncUploadPart>(body).Node)
                .OfType<ChatSyncNodeHeader>()
                .ToArray();
            if (expectedGeneration == 4)
            {
                var marker = nodes.Single(node => node.Kind == 11);
                Assert.That(marker.Id, Is.EqualTo(child.Data.Metadata.Id.ToString("D")));
                Assert.That(marker.ParentId, Is.EqualTo(root.Data.RootNode.Id.ToString("D")));
                Assert.That(marker.TurnId, Is.Null);
            }
            else
            {
                Assert.That(nodes, Is.Empty);
            }
        });
    }
}
