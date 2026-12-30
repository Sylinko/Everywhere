using Avalonia.Headless.NUnit;
using Everywhere.Automation;
using Everywhere.Chat;
using Everywhere.Core.Tests.Chat;
using Everywhere.Core.Tests.ProcessIsolation;
using Everywhere.Storage;

namespace Everywhere.Core.Tests.Harness;

public sealed partial class QueueAndSteerTests
{
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task VisualTurns_WhenProcessingChatInputs_OnlyAdvanceExistingContextsAtTurnBoundaries(bool hasVisualContext)
    {
        await using var harness = new TestChatHarness(visualBackend: new AutomationHostSessionTests.TestBackend());
        harness.ConfigureHandler((_, _, _) => Task.FromResult(CreateTextSseResponse("Done.")));
        var root = harness.Root;
        var service = harness.ChatService;
        var requests = harness.Requests;

        // With no retention, observing the same element yields a new ID exactly when its turn changes.
        var context = hasVisualContext ? await harness.AttachVisualContextAsync(maximumRetainedTurnCount: 0) : null;
        var query = new VisualQueryRequest { Directions = VisualContextTraverseDirections.Origin };
        await CheckAsync(0, 1);

        await service.SendMessageAsync(root, new UserChatMessage("Start", []), harness.Assistant);
        await CheckAsync(1, 2);

        root.PendingInputs.Enqueue(new UserChatMessage("Queued", []), ChatInputDeliveryMode.Queue, harness.Assistant);
        await CheckAsync(2, 3);

        root.PendingInputs.Enqueue(new UserChatMessage("Steer", []), ChatInputDeliveryMode.Steer, harness.Assistant);
        await CheckAsync(3, 3);

        await service.EditAsync(root, root.Data.SelectedTurns[^1].UserNode, new UserChatMessage("Edited", []));
        await CheckAsync(4, 4);

        service.Retry(root, root.Data.SelectedNodes[^1]);
        await CheckAsync(5, 5);

        var wake = new ChatBackgroundJobNotification("bg-1", "read_file", "Read", true, "Done", null, DateTimeOffset.UtcNow);
        root.PendingInputs.EnqueueWakeNotification(wake);
        root.RequestDrain();
        await CheckAsync(6, 6);

        service.Continue(root, root.Data.SelectedNodes[^1]);
        await CheckAsync(7, 6);

        var stopped = wake with { JobId = "bg-2", StoppedEpoch = root.PendingInputs.HardCancelEpoch };
        root.PendingInputs.EnqueueWakeNotification(stopped);
        root.RequestDrain();
        await CheckAsync(7, 6);
        Assert.That(root.Data.SelectedNodes[^1].Message, Is.TypeOf<BackgroundJobNotificationChatMessage>());

        async Task CheckAsync(int expectedRequests, int targetId)
        {
            await WaitUntilAsync(() => !root.HasWork && requests.Count == expectedRequests, TimeSpan.FromSeconds(5));
            Assert.That(root.VisualState.HasLiveContext, Is.EqualTo(hasVisualContext));
            if (context is null) return;

            var result = await context.BuildDefaultAsync(query);
            Assert.That(result.Content, Does.Contain($"id={targetId}"));
        }
    }

    [AvaloniaTest]
    public async Task Resume_WhenAnEarlierBranchChoiceSelectsACompletedReply_DoesNotAnswerItAgain()
    {
        await using var harness = new TestChatHarness();
        var root = harness.Root;
        var data = root.Data;
        harness.ConfigureHandler((_, _, _) => Task.FromResult(CreateTextSseResponse("Done.")));
        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Answered", []), harness.Assistant);
        await WaitUntilAsync(() => !root.HasWork, TimeSpan.FromSeconds(5));
        var answered = data.SelectedTurns.Single().UserNode;
        var reply = data.SelectedNodes[^1];
        data.CreateBranchOn(answered, new UserChatMessage("Unanswered", []));
        Assert.That(harness.ChatService.CanResume(root), Is.True);

        var gate = root.TryDeferWorkWhenIdle() ?? throw new AssertionException("Expected an idle conversation.");
        var switchBranch = root.SelectChildAsync(data.RootNode, answered);
        harness.ChatService.Resume(root);
        gate.SetResult();

        Assert.That(await switchBranch, Is.True);
        await WaitUntilAsync(() => !root.HasWork, TimeSpan.FromSeconds(5));
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(data.SelectedNodes[^1], Is.SameAs(reply));
        Assert.That(harness.Requests, Has.Count.EqualTo(1));
        Assert.That(harness.ChatService.CanResume(root), Is.False);
    }

    [AvaloniaTest]
    public async Task Resume_WhenAnEarlierBranchChoiceSelectsAnUnloadedTurn_LoadsTheReplyBeforeDrainingQueue()
    {
        await using var harness = new TestChatHarness();
        var storage = new ChatTurnStorage(harness.DbFactory);
        using var data = new ChatData();
        var interrupted = data.StartTurn(new UserChatMessage("Interrupted branch", []));
        data.Append(new AssistantChatMessage { IsCanceled = true });
        data.CreateBranchOn(interrupted, new UserChatMessage("Other branch", []));
        await storage.SaveDataAsync(data);

        await using var root = await storage.LoadContextAsync(data.Metadata.Id);
        Assert.That(harness.ChatService.CanResume(root), Is.False);
        await root.EnsureTurnLoadedAsync(root.Data.SelectedTurns.Single());
        var target = root.Data.FindNode(interrupted.Id) ?? throw new AssertionException("Expected the other branch.");
        Assert.That(target.IsMessageLoaded, Is.False);
        root.PendingInputs.Enqueue(new UserChatMessage("Later", []), ChatInputDeliveryMode.Queue, harness.Assistant);
        root.Cancel();
        harness.ConfigureHandler((_, _, _) => Task.FromResult(CreateTextSseResponse("Done.")));

        var gate = root.TryDeferWorkWhenIdle() ?? throw new AssertionException("Expected an idle conversation.");
        var switchBranch = root.SelectChildAsync(root.Data.RootNode, target);
        harness.ChatService.Resume(root);
        gate.SetResult();

        Assert.That(await switchBranch, Is.True);
        await WaitUntilAsync(() => !root.HasWork, TimeSpan.FromSeconds(5));
        Assert.That(harness.Requests, Has.Count.EqualTo(2));
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(harness.Requests[0].GetProperty("input").ToString(), Does.Contain("Interrupted branch").And.Not.Contain("Later"));
        Assert.That(harness.Requests[1].GetProperty("input").ToString(), Does.Contain("Later").And.Not.Contain("Other branch"));
    }

    [AvaloniaTest]
    public async Task EditAsync_WhenAnEarlierBranchChoiceHidesTheDraft_RejectsItBeforePublishing()
    {
        await using var harness = new TestChatHarness();
        var root = harness.Root;
        var data = root.Data;
        var original = data.StartTurn(new UserChatMessage("Original", []));
        var sibling = data.CreateBranchOn(original, new UserChatMessage("Sibling", []));
        var edit = new UserChatMessage("Edited sibling", []);

        // Both operations wait for the same sync publication. At submission the
        // draft is still visible, but by the time initialization runs it is not.
        var gate = root.TryDeferWorkWhenIdle() ?? throw new AssertionException("Expected an idle conversation.");
        var switchBranch = root.SelectChildAsync(data.RootNode, original);
        var submit = harness.ChatService.EditAsync(root, sibling, edit);
        gate.SetResult();

        Assert.That(await switchBranch, Is.True);
        Assert.That(await submit, Is.False);
        Assert.That(data.SelectedNodes[^1], Is.SameAs(original));
        Assert.That(data.RootNode.ChoiceCount, Is.EqualTo(2));
        Assert.That(edit.Owner, Is.Null);
        Assert.That(harness.Requests, Is.Empty);

        // Rejection keeps the draft available for submission on its own branch.
        Assert.That(await root.SelectChildAsync(data.RootNode, sibling), Is.True);
        harness.ConfigureHandler((_, _, _) => Task.FromResult(CreateTextSseResponse("Done.")));
        Assert.That(await harness.ChatService.EditAsync(root, sibling, edit), Is.True);
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(5));
        Assert.That(data.SelectedTurns.Single().UserNode.Message, Is.SameAs(edit));
        Assert.That(harness.Requests, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task SelectChildAsync_WhenOnlyABackgroundJobIsRunning_KeepsTheWakeOnTheRetriedBranch()
    {
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new SteerTestPlugin(onConsentTool: (_, execution, ct) =>
        {
            execution.TryMoveToBackground();
            return release.Task.WaitAsync(ct);
        });
        using var harness = new TestChatHarness(plugin);
        harness.ConfigureHandler((number, _, _) =>
        {
            return Task.FromResult(number switch
            {
                1 => CreateTextSseResponse("Original answer."),
                2 => CreateToolBatchSseResponse(("retry-probe", "consent_probe", "{}")),
                3 => CreateTextSseResponse("Checking in the background."),
                _ => CreateTextSseResponse("Updated answer.")
            });
        });

        var root = harness.Root;
        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Check the result.", []), harness.Assistant);
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(5));
        var turn = root.Data.SelectedTurns.Single();
        var original = turn.SelectedNodes.Single(node => node.Message is AssistantChatMessage);

        var completed = new List<ChatMessageNode>();
        harness.ChatService.TurnCompleted += (completion, _) =>
        {
            completed.Add(completion.AssistantNode);
            return Task.CompletedTask;
        };
        harness.ChatService.Retry(root, original);
        try
        {
            await WaitUntilAsync(
                () => root.BackgroundJobs.HasActiveJobs && !root.HasForegroundOperation,
                TimeSpan.FromSeconds(5));
            var retry = turn.SelectedNodes.First(node => node.Message is AssistantChatMessage);

            // A wake appends to the selected tail even after the foreground operation has ended.
            Assert.That(root.CanChangeBranch, Is.False);
            Assert.That(await root.SelectChildAsync(turn.UserNode, original), Is.False);
            var edit = new UserChatMessage("Change the request.", []);
            Assert.That(await harness.ChatService.EditAsync(root, turn.UserNode, edit), Is.False);
            harness.ChatService.Retry(root, retry);
            Assert.That(root.Data.GetCurrentChild(turn.UserNode), Is.SameAs(retry));
        }
        finally
        {
            release.TrySetResult("Confirmed.");
        }

        await WaitUntilAsync(() => !root.Reference.IsActive, TimeSpan.FromSeconds(5));
        var notification = turn.SelectedNodes
            .Select(node => node.Message)
            .OfType<BackgroundJobNotificationChatMessage>()
            .Single();
        Assert.That(notification.Output, Is.EqualTo("Confirmed."));
        Assert.That(turn.UserNode.ChoiceCount, Is.EqualTo(2));
        Assert.That(turn.SelectedNodes[^1].Message.ToString(), Is.EqualTo("Updated answer."));
        Assert.That(completed, Is.EqualTo(new[] { turn.SelectedNodes[^1] }));
        Assert.That(root.CanChangeBranch, Is.True);
        Assert.That(await root.SelectChildAsync(turn.UserNode, original), Is.True);
        Assert.That(turn.SelectedNodes[^1], Is.SameAs(original));
    }
}
