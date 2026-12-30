using Avalonia.Headless.NUnit;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Cloud;
using Everywhere.Core.Tests.Statistics;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.Storage;
using MessagePack;
using Microsoft.EntityFrameworkCore;
using Tabler.Avalonia;
using ZLinq;

namespace Everywhere.Core.Tests.Chat;

partial class ChatContextManagerIncrementalLoadingTests
{
    [AvaloniaTest]
    public async Task Save_WhenSubagentContinues_OnlyWritesNewBodiesAndKeepsEditsMadeDuringSave()
    {
        using var files = ChatTestDatabase.Create();
        var storage = new ChatTurnStorage(files.Factory);
        await using var root = new RootChatContext(new ChatData(), storage);
        var reset = root.Data.Append(new VisualContextResetChatMessage("reset", Guid.NewGuid()));
        root.Data.StartTurn(new UserChatMessage("Delegate", []));
        var title = new string('a', ChatMetadata.MaximumTopicLength);
        var agent = root.CreateSubagent($"  {title} overflow  ");
        var first = agent.Data.StartTurn(new UserChatMessage("Find sources", []));
        var reply = agent.Data.Append(new AssistantChatMessage());
        var call = root.Data.Append(Calls(Reference(first)));
        await storage.SaveDataAsync(root.Data);

        var next = agent.Data.StartTurn(new UserChatMessage("Compare", []));
        var summary = new ContextCompressionChatMessage(reply.Id, "model", ContextCompressionTrigger.Manual, null, null);
        summary.Complete("Found two sources", false, DateTimeOffset.UtcNow);
        var checkpoint = agent.Data.Append(summary);
        var capture = ChatWriteBatch.Capture(root.Data);
        var written = capture.Batch.Nodes.Where(node => node.Payload is not null).Select(node => node.Topology.Id);
        Assert.That(written, Is.EquivalentTo(new[] { next.Id, checkpoint.Id }));
        Assert.That(capture.Batch.Nodes.Any(node => node.Topology.Id == call.Id), Is.False);

        var answer = agent.Data.Append(new AssistantChatMessage());
        await storage.SaveChatContextAsync(capture.Batch);
        capture.Acknowledge(root.Data);
        Assert.That(agent.Data.PersistenceDirtyState.HasChanges, Is.True);
        await storage.SaveDataAsync(root.Data);
        Assert.That(ChatWriteBatch.Capture(root.Data).Batch.Nodes, Is.Empty);

        await using var db = await files.Factory.CreateDbContextAsync();
        Assert.That(await db.Chats.CountAsync(), Is.EqualTo(1));
        await using var cold = await storage.LoadContextAsync(root.Data.Metadata.Id);
        var loaded = cold.GetSubagent(agent.Data.Metadata.Id);
        Assert.That(loaded.Data.Metadata.Topic, Is.EqualTo(title));
        Assert.That(cold.Data.RootNode.Children, Is.EqualTo([reset.Id]));
        Assert.That(cold.Data.FindNode(first.Id), Is.Null);
        Assert.That(loaded.Data.RootNode.Message, Is.TypeOf<RootChatMessage>());
        await cold.EnsureTurnLoadedAsync(null);
        Assert.That(cold.Data.FindNode(reset.Id)?.IsMessageLoaded, Is.True);
        Assert.That(cold.Data.FindNode(call.Id)?.IsMessageLoaded, Is.False);
        Assert.That(loaded.Data.FindNode(next.Id)?.IsMessageLoaded, Is.False);

        var selection = await ChatHistoryBuilder.SelectContextMessagesAsync(loaded, loaded.Data.SelectedNodes, 0, 10000);
        Assert.That(selection.Messages.OfType<UserChatMessage>().Select(message => message.Content),
            Is.EqualTo(new[] { "Find sources", "Compare" }));
        Assert.That(selection.Messages.OfType<ContextCompressionChatMessage>().Single().Summary, Is.EqualTo("Found two sources"));
        Assert.That(loaded.Data.FindNode(answer.Id)?.IsMessageLoaded, Is.True);
        Assert.That(loaded.Data.FindNode(reply.Id)?.IsMessageLoaded, Is.False);
        Assert.That(cold.Data.FindNode(call.Id)?.IsMessageLoaded, Is.False);
    }

    [AvaloniaTest]
    public async Task ResolveSubagentTail_WhenTwoDevicesContinueOffline_ResumesTheCorrectBranchAfterSyncAndReopen()
    {
        using var files = ChatTestDatabase.Create();
        using var peerFiles = ChatTestDatabase.Create();
        await using var localDb = await files.Factory.CreateDbContextAsync();
        await using var peerDb = await peerFiles.Factory.CreateDbContextAsync();
        await new ChatSyncStateStore(localDb).EnrollAsync("A", 1);
        await new ChatSyncStateStore(peerDb).EnrollAsync("A", 1);
        var storage = new ChatTurnStorage(files.Factory) { SyncAccountId = "A" };
        var peerStorage = new ChatTurnStorage(peerFiles.Factory) { SyncAccountId = "A" };
        await using var manager = CreateManager(storage);
        manager.SignedInAccountId = "A";
        var root = manager.CreateChat(false);
        var chatId = root.Data.Metadata.Id;
        var parent = root.Data.StartTurn(new UserChatMessage("Start", []));
        var child = root.CreateSubagent("Research").Data;
        var first = child.StartTurn(new UserChatMessage("Initial", []));
        var fork = child.Append(new AssistantChatMessage());
        var common = root.Data.Append(Calls(Reference(first)));
        await CopyToPeerAsync(manager, chatId, localDb, peerStorage);
        await using var peer = await peerStorage.LoadContextAsync(chatId);
        var peerChild = peer.GetSubagent(child.Metadata.Id).Data;
        var left = peer.Data.StartTurn(new UserChatMessage("Left", []));
        var second = peerChild.StartTurn(new UserChatMessage("Left task", []));
        var leftReply = peerChild.Append(new AssistantChatMessage());
        var leftCall = peer.Data.Append(Calls(Reference(second)));
        await peerStorage.SaveDataAsync(peer.Data);
        await peerStorage.FreezeUploadAsync("A", chatId, true);
        var parts = await peerDb.SyncParts.Select(part => part.Body).ToArrayAsync();
        var uploads = parts.AsValueEnumerable()
            .Select(bytes => MessagePackSerializer.Deserialize<ChatSyncUploadPart>(bytes).Node)
            .OfType<ChatSyncNodeHeader>()
            .Select(node => Guid.Parse(node.Id))
            .ToArray();
        Assert.That(uploads, Is.EquivalentTo(new[] { left.Id, leftCall.Id, second.Id, leftReply.Id }));

        root.Data.StartTurn(new UserChatMessage("Right", []));
        var third = child.StartTurn(new UserChatMessage("Right task", []));
        var rightReply = child.Append(new AssistantChatMessage());
        var rightCall = root.Data.Append(Calls(Reference(third)));
        using var delta = await ChatSyncTransferTests.DownloadFrozenSnapshotAsync(peerDb, chatId, 1, 2);
        Assert.That(await manager.CommitReceivedSnapshotAsync("A", delta, false, CancellationToken.None), Is.True);
        Assert.That(child.FindNode(leftReply.Id)?.Parent?.Id, Is.EqualTo(second.Id));

        // Bypass the manager's live root and rebuild both conversations from SQLite.
        await using var cold = await storage.LoadContextAsync(chatId);
        var id = child.Metadata.Id;
        var agent = cold.GetSubagent(id);
        var active = cold.Data.SelectedNodes[^1];
        Assert.That(active.Id, Is.EqualTo(rightCall.Id));
        Assert.That((await cold.ResolveSubagentTailAsync(id, active))?.Id, Is.EqualTo(rightReply.Id));
        Assert.That(cold.Data.FindNode(common.Id)?.IsMessageLoaded, Is.False);
        Assert.That(cold.Data.FindNode(leftCall.Id)?.IsMessageLoaded, Is.False);

        var branch = cold.Data.FindNode(common.Id) ?? throw new AssertionException("Missing fork.");
        Assert.That(await cold.SelectChildAsync(branch, cold.Data.FindNode(left.Id)), Is.True);
        var endpoint = await cold.ResolveSubagentTailAsync(id, cold.Data.SelectedNodes[^1])
            ?? throw new AssertionException("Missing child turn.");
        Assert.That(endpoint.Id, Is.EqualTo(leftReply.Id));
        Assert.That(endpoint.IsMessageLoaded, Is.False);
        agent.Data.ShowPathTo(endpoint);
        Assert.That(agent.Data.PersistenceDirtyState.HasChanges, Is.False);
        Assert.That(agent.Data.FindNode(fork.Id)?.ChoiceChildId, Is.EqualTo(third.Id));
        Assert.That((await cold.ResolveSubagentTailAsync(id, active))?.Id, Is.EqualTo(rightReply.Id));
        Assert.That(await cold.ResolveSubagentTailAsync(id, cold.Data.SelectedNodes[1]), Is.Null);
        Assert.That(cold.Data.SelectedNodes[1].Id, Is.EqualTo(parent.Id));

        var followup = agent.Data.StartTurn(new UserChatMessage("Continue left", []));
        Assert.That(followup.Parent, Is.SameAs(endpoint));
        cold.Data.Append(Calls(Reference(followup)));
        await storage.SaveDataAsync(cold.Data);
        await using var reopened = await storage.LoadContextAsync(root.Data.Metadata.Id);
        Assert.That(reopened.GetSubagent(id).Data.SelectedNodes[^1].Id, Is.EqualTo(followup.Id));
        Assert.That(reopened.GetSubagent(id).Data.FindNode(rightReply.Id)?.Parent?.Id, Is.EqualTo(third.Id));
    }

    [AvaloniaTest]
    public void Subagent_WhenGraphsShareStorage_RejectsCrossingTheConversationBoundary()
    {
        using var data = new ChatData();
        data.StartTurn(new UserChatMessage("Delegate", []));
        var child = data.CreateSubagent("Research");
        Assert.Throws<InvalidOperationException>(() => child.Append(new AssistantChatMessage()));
        child.StartTurn(new UserChatMessage("Task", []));
        var nodes = ChatWriteBatch.Capture(data).Batch.Nodes.Select(write => write.Topology).ToArray();
        var rootIndex = Array.FindIndex(nodes, node => node.ParentId is null);
        var root = nodes[rootIndex];
        nodes[rootIndex] = root with { ChoiceChildId = child.RootNode.Id };
        Assert.Throws<InvalidDataException>(() => ChatTurnStorage.PartitionTopology(nodes));
        nodes[rootIndex] = root;
        var markerIndex = Array.FindIndex(nodes, node => node.Id == child.RootNode.Id);
        nodes[markerIndex] = nodes[markerIndex] with { ParentId = root.ChoiceChildId };
        Assert.Throws<InvalidDataException>(() => ChatTurnStorage.PartitionTopology(nodes));
    }

    [AvaloniaTest]
    public async Task ResolveSubagentTail_WhenQueuedInSameAssistant_IgnoresLaterCalls()
    {
        await using var root = new RootChatContext(new ChatData(), null);
        root.Data.StartTurn(new UserChatMessage("Start", []));
        var child = root.CreateSubagent("Research").Data;
        var first = child.StartTurn(new UserChatMessage("Initial", []));
        var later = child.StartTurn(new UserChatMessage("Later", []));
        var queued = Reference(later);
        var tail = root.Data.Append(Calls(Reference(first), queued, Reference(later)));
        Assert.That(await root.ResolveSubagentTailAsync(child.Metadata.Id, tail, queued), Is.SameAs(first));
        Assert.That(await root.ResolveSubagentTailAsync(child.Metadata.Id, tail), Is.SameAs(later));
    }

    private static FunctionCallChatMessage Reference(ChatMessageNode turn)
    {
        var tool = new FunctionCallChatMessage(TablerIconKind.Hammer, new DirectLocaleKey("Research"));
        tool.DisplaySink.AppendBlock(new ChatPluginSubagentReferenceBlock(turn.Data.Metadata.Id, turn.Id));
        return tool;
    }

    private static AssistantChatMessage Calls(params FunctionCallChatMessage[] functions)
    {
        var assistant = new AssistantChatMessage();
        assistant.AddSpan(new AssistantChatMessageFunctionCallSpan(functions));
        return assistant;
    }
}
