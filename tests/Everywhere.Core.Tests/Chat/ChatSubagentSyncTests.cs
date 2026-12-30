using Avalonia.Headless.NUnit;
using Everywhere.Chat;
using Everywhere.Cloud;
using Everywhere.Core.Tests.Statistics;
using Everywhere.Database;
using Everywhere.Storage;
using Microsoft.EntityFrameworkCore;

namespace Everywhere.Core.Tests.Chat;

partial class ChatContextManagerIncrementalLoadingTests
{
    [AvaloniaTest]
    public async Task CommitReceivedSnapshot_WhenPeerRetriesSubagent_UpdatesOpenBranchInPlaceAndLoadsNewAgentOnDemand()
    {
        using var localFiles = ChatTestDatabase.Create();
        using var peerFiles = ChatTestDatabase.Create();
        await using var localDb = await localFiles.Factory.CreateDbContextAsync();
        await using var peerDb = await peerFiles.Factory.CreateDbContextAsync();
        await new ChatSyncStateStore(localDb).EnrollAsync("A", 1);
        await new ChatSyncStateStore(peerDb).EnrollAsync("A", 1);
        await using var manager = CreateManager(new ChatTurnStorage(localFiles.Factory) { SyncAccountId = "A" });
        manager.SignedInAccountId = "A";
        var root = manager.CreateChat(false);
        var chatId = root.Data.Metadata.Id;
        var parent = root.Data.StartTurn(new UserChatMessage("Check the forecast", []));
        var agent = root.CreateSubagent("Forecast");
        var question = agent.Data.StartTurn(new UserChatMessage("Tokyo?", []));
        var reply = agent.Data.Append(Assistant("Cloudy"));
        var turn = agent.Data.SelectedTurns.Single();

        var peerStorage = new ChatTurnStorage(peerFiles.Factory) { SyncAccountId = "A" };
        await CopyToPeerAsync(manager, chatId, localDb, peerStorage);
        await using var peer = await peerStorage.LoadContextAsync(chatId);
        var peerAgent = peer.GetSubagent(agent.Data.Metadata.Id);
        var peerReply = peerAgent.Data.SelectedNodes[^1];
        await peerAgent.EnsureTurnLoadedAsync(peerReply.Turn);
        peerAgent.Data.Metadata.Rename("Tokyo forecast");
        ((AssistantChatMessage)peerReply.Message).AddSpan(new AssistantChatMessageTextSpan(" until noon"));
        var retry = peerAgent.Data.CreateBranchOn(peerReply, Assistant("Sunny"));
        var delegated = peer.Data.Append(Assistant("Check precipitation"));
        var second = peer.CreateSubagent("Rain", delegated.Id);
        var request = second.Data.StartTurn(new UserChatMessage("Chance of rain?", []));
        await peerStorage.SaveDataAsync(peer.Data);
        await peerStorage.FreezeUploadAsync("A", chatId, true);

        using var delta = await ChatSyncTransferTests.DownloadFrozenSnapshotAsync(peerDb, chatId, 1, 2);
        Assert.That(await manager.CommitReceivedSnapshotAsync("A", delta, false, CancellationToken.None), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.GetSubagent(agent.Data.Metadata.Id), Is.SameAs(agent));
            Assert.That(agent.Data.Metadata.Topic, Is.EqualTo("Tokyo forecast"));
            Assert.That(agent.Data.SelectedTurns.Single(), Is.SameAs(turn));
            Assert.That(agent.Data.SelectedNodes[^1], Is.SameAs(reply));
            Assert.That(turn.SelectedNodes[^1], Is.SameAs(reply));
            Assert.That(reply.Message.ToString(), Does.Contain("until noon"));
            Assert.That(question.ChoiceChildId, Is.EqualTo(retry.Id));
            Assert.That(agent.Data.HasSyncedBranchUpdate, Is.True);
            Assert.That(root.Data.SelectedNodes[^1], Is.SameAs(parent));
            Assert.That(root.Data.RootNode.Children, Is.EqualTo([parent.Id]));
        }

        agent.Data.FollowDurableChoices();
        Assert.That(agent.Data.SelectedNodes[^1].Id, Is.EqualTo(retry.Id));
        Assert.That(agent.Data.FindNode(reply.Id), Is.SameAs(reply));
        var added = root.GetSubagent(second.Data.Metadata.Id);
        Assert.That(added.Data.Metadata.SubagentSpawnNodeId, Is.EqualTo(delegated.Id));
        Assert.That(root.Data.SelectedNodes, Does.Not.Contain(root.Data.FindNode(delegated.Id)));
        var pending = added.Data.SelectedNodes[^1];
        Assert.That(pending.Id, Is.EqualTo(request.Id));
        Assert.That(pending.IsMessageLoaded, Is.False);
        await added.EnsureTurnLoadedAsync(pending.Turn);
        Assert.That(((UserChatMessage)pending.Message).Content, Is.EqualTo("Chance of rain?"));
        await manager.FlushPendingSavesAsync();
        Assert.That(await localDb.SyncPending.AnyAsync(), Is.False);
    }

    private static async Task CopyToPeerAsync(ChatContextManager manager, Guid chatId, ChatV2DbContext localDb, ChatTurnStorage peer)
    {
        // Both devices share revision 1. A receipt clears the uploader's pending edits;
        // the following download advances its applied head, just as in ChatSyncSession.
        await manager.PrepareUploadAsync("A", chatId, CancellationToken.None);
        using var initial = await ChatSyncTransferTests.DownloadFrozenSnapshotAsync(localDb, chatId, 0, 1);
        var commitId = await localDb.SyncSubmissions.Select(row => row.CommitId).SingleAsync();
        await using (var transaction = await localDb.Database.BeginTransactionAsync())
        {
            var receipt = new ChatSyncCommitResult(commitId.ToString("D"), 1, initial.Head.Bytes, 1024 * 1024);
            await new ChatSyncStateStore(localDb).AcknowledgeAsync("A", receipt);
            await transaction.CommitAsync();
        }
        Assert.That(await manager.CommitReceivedSnapshotAsync("A", initial, false, CancellationToken.None), Is.True);
        await peer.MergeSnapshotAsync("A", initial, new HashSet<Guid>(), false, CancellationToken.None);
    }
}
