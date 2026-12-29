using Avalonia.Headless.NUnit;
using Everywhere.Chat;

namespace Everywhere.Core.Tests.Harness;

public sealed partial class QueueAndSteerTests
{
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Resume_WhenSteerBecomesQueueBeforeDelivery_ContinuesTheInterruptedReplyFirst(bool shouldToggleAfterResume)
    {
        await using var harness = new TestChatHarness();
        var root = harness.Root;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ConfigureHandler(async (number, _, token) =>
        {
            if (number == 1)
            {
                started.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return CreateTextSseResponse(number == 2 ? "Resumed answer." : "Next answer.");
        });

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("First question", []), harness.Assistant);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var next = new UserChatMessage("Next question", []);
        await harness.ChatService.SubmitMessageAsync(root, next, harness.Assistant, ChatInputDeliveryMode.Steer);
        root.Cancel();
        await WaitUntilAsync(() => !root.HasWork, TimeSpan.FromSeconds(5));

        var item = root.PendingInputs.WaitingItems.Single();
        var gate = root.TryDeferWorkWhenIdle() ?? throw new AssertionException("Expected an idle conversation.");
        try
        {
            if (!shouldToggleAfterResume)
            {
                root.PendingInputs.TryToggleDeliveryMode(item.Id, out _);
            }

            harness.ChatService.Resume(root);
            if (shouldToggleAfterResume)
            {
                root.PendingInputs.TryToggleDeliveryMode(item.Id, out _);
            }
        }
        finally
        {
            gate.SetResult();
        }

        await WaitUntilAsync(() => !root.HasWork, TimeSpan.FromSeconds(5));
        Assert.That(harness.Requests, Has.Count.EqualTo(3));
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(harness.Requests[1].GetProperty("input").ToString(), Does.Not.Contain(next.Content));
        Assert.That(harness.Requests[2].GetProperty("input").ToString(), Does.Contain("Resumed answer.").And.Contain(next.Content));
        Assert.That(root.Data.SelectedTurns, Has.Count.EqualTo(2));
        Assert.That(root.Data.SelectedTurns[^1].UserNode.Message, Is.SameAs(next));
    }

    [AvaloniaTest]
    public async Task SendMessage_AfterStopPausesSteer_RunsToolsWithoutDeliveringThePausedInput()
    {
        using var harness = new TestChatHarness(new SteerTestPlugin(onSerialTool: () => "Tool completed."));
        var root = harness.Root;
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("first", "serial_probe", "{}"))
            : CreateTextSseResponse("Done.")));

        var pending = root.PendingInputs.Enqueue(new UserChatMessage("Old steer", []), ChatInputDeliveryMode.Steer, harness.Assistant);
        root.Cancel();

        var accepted = await harness.ChatService.SendMessageAsync(root, new UserChatMessage("New request", []), harness.Assistant);
        Assert.That(accepted, Is.True);
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(5));

        var input = harness.Requests[1].GetProperty("input");
        var result = input.EnumerateArray().Single(step => step.GetProperty("type").GetString() == "function_result");
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(GetToolResultText(result), Does.Contain("Tool completed."));
        Assert.That(input.ToString(), Does.Not.Contain("Old steer"));
        Assert.That(root.PendingInputs.IsDrainPaused, Is.True);
        Assert.That(root.PendingInputs.WaitingItems.Single(), Is.SameAs(pending));
    }

    [AvaloniaTest]
    public async Task Steer_WhenOlderInputIsPaused_DetachesTheNewToolAndLeavesTheQueueInOrder()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new SteerTestPlugin(onBackgroundTool: async ct =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return "Tool completed.";
        });
        await using var harness = new TestChatHarness(plugin);
        var root = harness.Root;
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("first", "bg_probe", """{"title":"Long task"}"""))
            : CreateTextSseResponse("Done.")));

        var pending = root.PendingInputs.Enqueue(new UserChatMessage("Old queue", []), ChatInputDeliveryMode.Queue, harness.Assistant);
        root.Cancel();

        var next = new UserChatMessage("Next turn", []);
        try
        {
            await harness.ChatService.SendMessageAsync(root, new UserChatMessage("New request", []), harness.Assistant);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await harness.ChatService.SubmitMessageAsync(root, next, harness.Assistant, ChatInputDeliveryMode.Queue);
            await harness.ChatService.SubmitMessageAsync(
                root,
                new UserChatMessage("Fresh steer", []),
                harness.Assistant,
                ChatInputDeliveryMode.Steer);

            await WaitUntilAsync(() => root is { HasForegroundOperation: false, BackgroundJobs.HasActiveJobs: true }, TimeSpan.FromSeconds(5));
            var input = harness.Requests[1].GetProperty("input").ToString();
            Assert.That(input, Does.Contain("Fresh steer").And.Not.Contain("Old queue").And.Not.Contain("Next turn"));
        }
        finally
        {
            release.TrySetResult();
        }

        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(5));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.PendingInputs.IsDrainPaused, Is.True);
            Assert.That(root.PendingInputs.WaitingItems.Select(item => item.Message), Is.EqualTo(new[] { pending.Message, next }));
        }

        // Withdrawing the last paused item must unblock the FIFO even if the tool has already finished.
        Assert.That(root.PendingInputs.TryWithdraw(pending.Id, out _), Is.True);
        await WaitUntilAsync(() => root is { IsBusy: false, PendingInputs.WaitingCount: 0 }, TimeSpan.FromSeconds(5));
        Assert.That(root.Data.SelectedTurns.Last().UserNode.Message, Is.SameAs(next));
    }

    [AvaloniaTest]
    public void ToggleDeliveryMode_WhenPaused_KeepsSteerPendingWithoutRequestingHandoff()
    {
        using var queue = new ChatPendingInputQueue();
        var pending = queue.Enqueue(new UserChatMessage("Later", []), ChatInputDeliveryMode.Queue, null);
        queue.CancelDrain();

        var requests = 0;
        queue.SteerRequested += () => requests++;
        Assert.That(queue.TryToggleDeliveryMode(pending.Id, out var mode), Is.True);
        Assert.That(mode, Is.EqualTo(ChatInputDeliveryMode.Steer));
        Assert.That(requests, Is.Zero);
        Assert.That(queue.TakeForInjection().Steers, Is.Empty);

        var fresh = queue.Enqueue(new UserChatMessage("Fresh", []), ChatInputDeliveryMode.Steer, null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(queue.HasPendingTurnWork, Is.True);
            Assert.That(queue.HasPendingWork(canStartTurn: false), Is.True);
        }

        Assert.That(queue.TakeNext(canStartTurn: false).Steers.Single(), Is.SameAs(fresh));
        Assert.That(queue.TryTakeSteer(fresh), Is.True);
        Assert.That(queue.HasPendingTurnWork, Is.False);

        Assert.That(queue.ResumeDrain(), Is.True);
        Assert.That(queue.TakeForInjection().Steers.Single(), Is.SameAs(pending));
        Assert.That(queue.TryTakeSteer(pending), Is.True);
    }

    [AvaloniaTest]
    public void Steer_WhenDeliveryChangesAfterSelection_RespectsWithdrawalAndQueueOrder()
    {
        using var queue = new ChatPendingInputQueue();
        var earlier = queue.Enqueue(new UserChatMessage("Earlier", []), ChatInputDeliveryMode.Queue, null);
        var later = queue.Enqueue(new UserChatMessage("Later", []), ChatInputDeliveryMode.Steer, null);
        var withdrawn = queue.Enqueue(new UserChatMessage("Draft", []), ChatInputDeliveryMode.Steer, null);
        var selected = queue.TakeForInjection().Steers;

        Assert.That(queue.TryToggleDeliveryMode(later.Id, out _), Is.True);
        Assert.That(queue.TryWithdraw(withdrawn.Id, out _), Is.True);
        Assert.That(queue.TryTakeSteer(selected[0]), Is.False);
        Assert.That(queue.TryTakeSteer(selected[1]), Is.False);
        Assert.That(queue.TakeNext(canStartTurn: true).Queued, Is.SameAs(earlier));
        Assert.That(queue.TakeNext(canStartTurn: true).Queued, Is.SameAs(later));
    }

    [AvaloniaTest]
    [TestCase(ChatInputDeliveryMode.Queue, false)]
    [TestCase(ChatInputDeliveryMode.Queue, true)]
    [TestCase(ChatInputDeliveryMode.Steer, false)]
    public async Task SubmitMessage_WhenLastJobReleasesItsTurn_DeliversWakeBeforeNewInput(ChatInputDeliveryMode mode, bool hasEarlierInput)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, ct) =>
        {
            execution.TryMoveToBackground();
            await release.Task.WaitAsync(ct);
            return "Background result";
        });
        await using var harness = new TestChatHarness(plugin);
        var root = harness.Root;
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("first", "consent_probe", "{}"))
            : CreateTextSseResponse("Done.")));

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("First", []), harness.Assistant);
        await WaitUntilAsync(() => !root.HasForegroundOperation && root.HasActiveBackgroundJobsForCurrentTurn, TimeSpan.FromSeconds(5));
        var earlier = new UserChatMessage("Earlier", []);
        if (hasEarlierInput)
        {
            // A direct-only caller retains its input when the turn is held. The composer can queue it instead.
            Assert.That(await harness.ChatService.SendMessageAsync(root, earlier, harness.Assistant), Is.False);
            Assert.That(await harness.ChatService.SubmitMessageAsync(root, earlier, harness.Assistant, ChatInputDeliveryMode.Queue), Is.True);
        }

        var owner = root.Data.SelectedTurns.Single();
        var message = new UserChatMessage("Last", []);
        var submission = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.Invalidated += OnTurnInvalidated;
        release.SetResult();

        Assert.That(await submission.Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
        await WaitUntilAsync(() => !root.IsBusy && root.PendingInputs.WaitingCount == 0, TimeSpan.FromSeconds(5));

        var history = root.Data.SelectedNodes.Where(node => node.Message is UserChatMessage or BackgroundJobNotificationChatMessage).ToArray();
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(history[1].Message, Is.TypeOf<BackgroundJobNotificationChatMessage>());
        Assert.That(history[1].Turn, Is.SameAs(owner));
        if (hasEarlierInput)
        {
            Assert.That(history[2].Message, Is.SameAs(earlier));
        }

        Assert.That(history[^1].Message, Is.SameAs(message));
        Assert.That(history[^1].Turn == owner, Is.EqualTo(mode == ChatInputDeliveryMode.Steer));

        void OnTurnInvalidated(object? sender, EventArgs args)
        {
            // Submit exactly when the last hold drops. Waiting for idle would miss the wake handoff.
            if (owner.HasActiveBackgroundJobs) return;

            owner.Invalidated -= OnTurnInvalidated;
            submission.SetResult(harness.ChatService.SubmitMessageAsync(root, message, harness.Assistant, mode));
        }
    }
}
