using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Everywhere.Chat;
using Everywhere.Core.Tests.Chat;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.Statistics;
using Everywhere.Storage;
using Everywhere.Views;
using NSubstitute;
using Tabler.Avalonia;

namespace Everywhere.Core.Tests.Harness;

public sealed partial class QueueAndSteerTests
{
    [AvaloniaTest]
    public async Task Steer_DuringNonDetachableToolSetup_SkipsTheUnstartedInvocation()
    {
        var calls = 0;
        var plugin = new SteerTestPlugin(onSerialTool: () =>
        {
            Interlocked.Increment(ref calls);
            return "unexpected";
        });
        using var harness = new TestChatHarness(plugin);
        var root = harness.Root;
        harness.ConfigureHandler((number, _, _) =>
        {
            if (number != 1) return Task.FromResult(CreateTextSseResponse("Understood."));

            root.Data.SelectedTurns.Single().Invalidated += OnTurnInvalidated;
            return Task.FromResult(CreateToolBatchSseResponse(("serial", "serial_probe", "{}")));
        });

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Run", []), harness.Assistant);
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(5));
        var message = root.Data.SelectedNodes.Select(node => node.Message).OfType<AssistantChatMessage>().First();
        var result = message.Items.OfType<AssistantChatMessageFunctionCallSpan>().Single().Items.Single().Results.Single();
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(calls, Is.Zero);
        Assert.That(result.Result, Does.Contain("Skipped"));
        Assert.That(harness.Requests[1].GetProperty("input").ToString(), Does.Contain("Change course"));

        void OnTurnInvalidated(object? sender, EventArgs args)
        {
            // The cancel action is installed during context construction, before tool entry.
            if (root.Data.SelectedNodes[^1].Message is not AssistantChatMessage assistant) return;
            var pending = assistant.Items.OfType<AssistantChatMessageFunctionCallSpan>().SelectMany(span => span.Items);
            if (!pending.Any(item => item.CanCancel)) return;

            root.Data.SelectedTurns.Single().Invalidated -= OnTurnInvalidated;
            root.PendingInputs.Enqueue(new UserChatMessage("Change course", []), ChatInputDeliveryMode.Steer, harness.Assistant);
        }
    }

    [AvaloniaTest]
    public async Task StopAsync_WithActiveAndQueuedTools_PersistsBothOutcomesWithoutWakingTheModel()
    {
        var calls = 0;
        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, ct) =>
        {
            Interlocked.Increment(ref calls);
            execution.TryMoveToBackground();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return "unreachable";
        });
        using var harness = new TestChatHarness(plugin);
        var root = harness.Root;
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(
                ("first", "consent_probe", """{"title":"Active"}"""),
                ("second", "consent_probe", """{"title":"Queued"}"""))
            : CreateTextSseResponse("Waiting.")));

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Start both", []), harness.Assistant);
        await WaitUntilAsync(() => root.BackgroundJobs.ActiveJobs.Count == 2 && !root.HasForegroundOperation, TimeSpan.FromSeconds(10));
        await root.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await harness.ContextManager.FlushPendingChatAsync(root, CancellationToken.None);
        await using var reopened = await new ChatTurnStorage(harness.DbFactory).LoadContextAsync(root.Data.Metadata.Id);
        foreach (var turn in reopened.Data.SelectedTurns)
        {
            await reopened.EnsureTurnLoadedAsync(turn);
        }

        var wakes = reopened.Data.SelectedNodes.Select(node => node.Message).OfType<BackgroundJobNotificationChatMessage>().ToArray();
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(wakes.Select(wake => wake.JobId), Is.EquivalentTo(root.BackgroundJobs.ListJobs().Select(job => job.JobId)));
        Assert.That(wakes.Single(wake => wake.Label == "Active").ErrorMessage, Is.EqualTo("Stopped."));
        Assert.That(wakes.Single(wake => wake.Label == "Queued").ErrorMessage, Is.EqualTo("Canceled before execution."));
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(harness.Requests, Has.Count.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task Cancel_DuringHandoffSnapshot_CancelsToolAndLeavesSteerEditable()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = default(RootChatContext);
        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, ct) =>
        {
            var chat = owner ?? throw new AssertionException("The harness has no active chat.");
            execution.SetBackgroundOutput(() =>
            {
                chat.Cancel();
                canceled.SetResult(ct.IsCancellationRequested);
                return "snapshot";
            });
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return "unreachable";
        });
        using var harness = new TestChatHarness(plugin);
        var root = harness.Root;
        owner = root;
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("first", "consent_probe", "{}"))
            : CreateTextSseResponse("Unexpected.")));

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Start", []), harness.Assistant);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await harness.ChatService.SubmitMessageAsync(root, new UserChatMessage("Steer", []), harness.Assistant, ChatInputDeliveryMode.Steer);
        var wasCanceledDuringCapture = await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(wasCanceledDuringCapture, Is.True);
        Assert.That(root.PendingInputs.IsDrainPaused, Is.True);
        Assert.That(root.PendingInputs.WaitingCount, Is.EqualTo(1));
        Assert.That(root.Data.SelectedNodes.Count(node => node.Message is UserChatMessage), Is.EqualTo(1));
        Assert.That(harness.Requests, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Cancel_DuringFirstSteerPreparation_PausesTheUndeliveredSteerUntilResume(bool shouldResumeBeforePreparation)
    {
        await using var harness = new TestChatHarness();
        var root = harness.Root;
        var mod = ModAttachmentTests.CreateModContext("author.test");
        var handler = new BlockingSteerAttachmentHandler();
        await using var registration = harness.ModAttachments.Register(mod, handler);
        var attachment = handler.Create(mod, new DirectLocaleKey("Skill"), TablerIconKind.Sparkles, "pending");
        var start = new UserChatMessage("Start", []);
        var first = new UserChatMessage("First steer", [attachment]);
        var second = new UserChatMessage("Second steer", []);
        var finishReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ConfigureHandler(async (number, _, token) =>
        {
            if (number == 1) await finishReply.Task.WaitAsync(token);
            return CreateTextSseResponse("Done.");
        });

        await harness.ChatService.SendMessageAsync(root, start, harness.Assistant);
        await WaitUntilAsync(() => harness.Requests.Count == 1, TimeSpan.FromSeconds(5));
        await root.Presentation.PrepareInitialWindowAsync();
        var rows = root.Presentation.Rows;
        await harness.ChatService.SubmitMessageAsync(root, first, harness.Assistant, ChatInputDeliveryMode.Steer);
        await harness.ChatService.SubmitMessageAsync(root, second, harness.Assistant, ChatInputDeliveryMode.Steer);
        Dispatcher.UIThread.RunJobs();

        var pending = rows.OfType<PendingSteerPresentationRow>().ToArray();
        Assert.That(pending.Select(row => row.Item.Message), Is.EqualTo(new[] { first, second }));
        Assert.That(pending[0].State.Attachments.Single(), Is.SameAs(attachment));
        Assert.That(pending[1].Item.IsPaused, Is.False);
        Assert.That(root.PendingInputs.QueuedItems, Is.Empty);

        if (shouldResumeBeforePreparation)
        {
            root.Cancel();
            await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));
            harness.ChatService.Resume(root);
        }
        else
        {
            finishReply.SetResult();
        }

        // The first Steer is already in history. Stop pauses only the second bubble.
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        root.Cancel();
        await WaitUntilAsync(
            () => !root.IsBusy && root.CanChangeBranch && rows.OfType<ChatMessagePresentationRow>().Any(row => row.Node.Message == first),
            TimeSpan.FromSeconds(5));
        var published = root.Data.GetAllNodes().Select(node => node.Message).OfType<UserChatMessage>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.PendingInputs.IsDrainPaused, Is.True);
            Assert.That(root.PendingInputs.WaitingItems.Select(item => item.Message), Is.EqualTo(new[] { second }));
            Assert.That(rows.OfType<PendingSteerPresentationRow>().Single(), Is.SameAs(pending[1]));
            Assert.That(pending[1].Item.IsPaused, Is.True);
            Assert.That(published, Is.EquivalentTo(new[] { start, first }));
        }

        var other = harness.ContextManager.CreateChat(isTemporary: false);
        await other.Presentation.PrepareInitialWindowAsync();
        Assert.That(other.Presentation.Rows.OfType<PendingSteerPresentationRow>(), Is.Empty);
        harness.ContextManager.CurrentMetadata = root.Data.Metadata;
        await WaitUntilAsync(() => harness.Root == root, TimeSpan.FromSeconds(5));
        Assert.That(harness.Root.Presentation.Rows.OfType<PendingSteerPresentationRow>().Single(), Is.SameAs(pending[1]));
        Assert.That(pending[1].IsPending, Is.True);

        harness.ChatService.Resume(root);
        await WaitUntilAsync(
            () => !root.IsBusy && root.CanChangeBranch && rows.OfType<ChatMessagePresentationRow>().Any(row => row.Node.Message == second),
            TimeSpan.FromSeconds(5));
        var expected = new[] { start, first, second };
        var messages = root.Data.SelectedNodes.Select(node => node.Message).OfType<UserChatMessage>();
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(root.PendingInputs.WaitingCount, Is.Zero);
        Assert.That(rows.OfType<PendingSteerPresentationRow>(), Is.Empty);
        Assert.That(rows.OfType<ChatMessagePresentationRow>().Select(row => row.Node.Message).OfType<UserChatMessage>(), Is.EqualTo(expected));
        Assert.That(messages, Is.EqualTo(expected));
        Assert.That(harness.Requests, Has.Count.EqualTo(2));
        Assert.That(harness.Requests[^1].GetProperty("input").ToString(), Does.Contain(first.Content).And.Contain(second.Content));
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Cancel_DuringDirectSteer_KeepsBackgroundOutcomeOnTheSelectedPath(bool hasCompletedBeforeStop)
    {
        var finishTool = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, ct) =>
        {
            execution.TryMoveToBackground();
            await finishTool.Task.WaitAsync(ct);
            return "Background result";
        });
        await using var harness = new TestChatHarness(plugin);
        var root = harness.Root;
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("first", "consent_probe", "{}"))
            : CreateTextSseResponse("Waiting.")));

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Start", []), harness.Assistant);
        await WaitUntilAsync(() => root is { HasForegroundOperation: false, BackgroundJobs.HasActiveJobs: true }, TimeSpan.FromSeconds(5));
        var job = root.BackgroundJobs.ActiveJobs.Single();

        // The Steer is in the tree, but the foreground still owns its next append. A completion
        // recorded under the Steer too soon would become a hidden sibling of the assistant.
        var recording = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRecording = new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Statistics.RecordTurnAsync(
                Arg.Any<ChatData>(),
                Arg.Any<ChatMessageNode?>(),
                StatisticsTurnKind.Send,
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                recording.TrySetResult();
                return finishRecording.Task;
            });

        var steer = new UserChatMessage("Status?", []);
        try
        {
            await harness.ChatService.SubmitMessageAsync(root, steer, harness.Assistant, ChatInputDeliveryMode.Steer);
            await recording.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await root.Presentation.PrepareInitialWindowAsync();
            var rows = root.Presentation.Rows;
            Assert.That(rows.OfType<PendingSteerPresentationRow>(), Is.Empty);
            var delivered = rows.OfType<ChatMessagePresentationRow>().Single(row => row.State is ChatUserState { IsSteered: true });
            Assert.That(delivered.Node.Message, Is.SameAs(steer));

            if (hasCompletedBeforeStop)
            {
                finishTool.SetResult();
                await WaitUntilAsync(() => root.PendingInputs.HasPendingWakes, TimeSpan.FromSeconds(5));
            }

            root.Cancel();
            await WaitUntilAsync(() => job.IsCompleted, TimeSpan.FromSeconds(5));
        }
        finally
        {
            finishRecording.TrySetResult(null);
            finishTool.TrySetResult();
        }

        await WaitUntilAsync(() => root is { IsBusy: false, CanChangeBranch: true }, TimeSpan.FromSeconds(5));
        var selected = root.Data.SelectedNodes;
        var wake = selected.Select(node => node.Message).OfType<BackgroundJobNotificationChatMessage>().Single();
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(selected, Is.EquivalentTo(root.Data.GetAllNodes()));
        Assert.That(selected.Single(node => node.Message == steer).Children, Has.Count.EqualTo(1));
        Assert.That(wake.JobId, Is.EqualTo(job.JobId));
        Assert.That(wake.IsSuccess, Is.EqualTo(hasCompletedBeforeStop));
        if (hasCompletedBeforeStop)
        {
            Assert.That(wake.Output, Is.EqualTo("Background result"));
        }
        else
        {
            Assert.That(wake.ErrorMessage, Is.EqualTo("Stopped."));
        }

        Assert.That(root.PendingInputs.HasPendingWakes, Is.False);
        Assert.That(harness.Requests, Has.Count.EqualTo(2));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Queue_WhenStoppedToolFinishesAfterSubmission_RecordsTheOutcomeBeforeStartingTheNextTurn(bool hasActiveSteer)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishTool = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSteer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new SteerTestPlugin(onBackgroundTool: _ =>
        {
            started.SetResult();
            // Stop requests cancellation, but the tool still has to finish its cleanup.
            return finishTool.Task;
        });
        await using var harness = new TestChatHarness(plugin);
        var root = harness.Root;
        harness.ConfigureHandler(async (number, _, token) =>
        {
            if (number == 1) return CreateToolBatchSseResponse(("first", "bg_probe", """{"title":"Slow task"}"""));
            if (hasActiveSteer && number == 3) await finishSteer.Task.WaitAsync(token);
            return CreateTextSseResponse("Done.");
        });

        var next = new UserChatMessage("Next task", []);
        try
        {
            await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Start", []), harness.Assistant);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var steer = new UserChatMessage("Progress?", []);
            await harness.ChatService.SubmitMessageAsync(root, steer, harness.Assistant, ChatInputDeliveryMode.Steer);
            await WaitUntilAsync(() => root is { HasForegroundOperation: false, BackgroundJobs.HasActiveJobs: true }, TimeSpan.FromSeconds(5));

            var owner = root.Data.SelectedTurns.Single();
            root.Cancel();
            if (hasActiveSteer)
            {
                var followUp = new UserChatMessage("What happened?", []);
                await harness.ChatService.SubmitMessageAsync(root, followUp, harness.Assistant, ChatInputDeliveryMode.Steer);
                await WaitUntilAsync(() => harness.Requests.Count == 3, TimeSpan.FromSeconds(5));
            }

            var accepted = await harness.ChatService.SubmitMessageAsync(root, next, harness.Assistant, ChatInputDeliveryMode.Queue);
            Assert.That(accepted, Is.True);
            Assert.That(root.PendingInputs.WaitingCount, Is.EqualTo(1));

            // Make the late result available before the Steer can drain the next turn.
            finishTool.SetResult("Late tool result");
            await WaitUntilAsync(() => !owner.HasActiveBackgroundJobs, TimeSpan.FromSeconds(5));
        }
        finally
        {
            finishTool.TrySetResult("Late tool result");
            finishSteer.TrySetResult();
        }

        await WaitUntilAsync(() => root is { IsBusy: false, CanChangeBranch: true, PendingInputs.WaitingCount: 0 }, TimeSpan.FromSeconds(5));
        var notification = root.Data.SelectedNodes.Single(node => node.Message is BackgroundJobNotificationChatMessage);
        var input = harness.Requests[^1].GetProperty("input").ToString();
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(root.Data.SelectedTurns, Has.Count.EqualTo(2));
        Assert.That(notification.Turn, Is.SameAs(root.Data.SelectedTurns[0]));
        Assert.That(root.Data.SelectedTurns[^1].UserNode.Message, Is.SameAs(next));
        Assert.That(harness.Requests, Has.Count.EqualTo(hasActiveSteer ? 4 : 3));
        Assert.That(input, Does.Contain("Late tool result").And.Contain("Next task"));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Steer_WhenStoppedJobFinishesAfterNewReply_KeepsTheReplyFinalAcrossReload(bool isPendingSteer)
    {
        var finishTool = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new SteerTestPlugin(onConsentTool: (_, execution, _) =>
        {
            execution.TryMoveToBackground();
            return finishTool.Task;
        });
        await using var harness = new TestChatHarness(plugin);
        var root = harness.Root;
        var completions = new List<(ChatMessageNode Reply, bool IsBusy)>();
        harness.ChatService.TurnCompleted += (turn, _) =>
        {
            completions.Add((turn.AssistantNode, turn.Context.IsBusy));
            return Task.CompletedTask;
        };
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number switch
        {
            1 => CreateToolBatchSseResponse(("first", "consent_probe", "{}")),
            2 => CreateTextSseResponse("Waiting."),
            _ => CreateTextSseResponse("New reply.")
        }));

        try
        {
            await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Start", []), harness.Assistant);
            await WaitUntilAsync(() => root is { HasForegroundOperation: false, BackgroundJobs.HasActiveJobs: true }, TimeSpan.FromSeconds(5));
            root.Cancel();
            var steer = new UserChatMessage("What happened?", []);
            if (isPendingSteer)
            {
                root.PendingInputs.Enqueue(steer, ChatInputDeliveryMode.Steer, harness.Assistant);
            }
            else
            {
                await harness.ChatService.SubmitMessageAsync(root, steer, harness.Assistant, ChatInputDeliveryMode.Steer);
            }

            await WaitUntilAsync(() => harness.Requests.Count == 3 && !root.HasForegroundOperation, TimeSpan.FromSeconds(5));
            Assert.That(completions, Is.Empty);
        }
        finally
        {
            finishTool.TrySetResult("Late result");
        }

        await WaitUntilAsync(() => !root.Reference.IsActive, TimeSpan.FromSeconds(5));
        Assert.That(completions, Is.EqualTo(new[] { (root.Data.ContinuationTarget, false) }));
        await AssertReplyAsync(root, harness.ChatService);
        harness.ChatService.Resume(root);
        await WaitUntilAsync(() => root is { IsBusy: false, CanChangeBranch: true }, TimeSpan.FromSeconds(5));
        Assert.That(harness.Requests, Has.Count.EqualTo(3));

        await harness.ContextManager.FlushPendingChatAsync(root, CancellationToken.None);
        await using var reopened = await new ChatTurnStorage(harness.DbFactory).LoadContextAsync(root.Data.Metadata.Id);
        await reopened.EnsureTurnLoadedAsync(reopened.Data.SelectedTurns.Single());
        await AssertReplyAsync(reopened, harness.ChatService);

        static async Task AssertReplyAsync(RootChatContext context, ChatService service)
        {
            await context.Presentation.PrepareInitialWindowAsync();
            var rows = context.Presentation.Rows;
            using var assertions = Assert.EnterMultipleScope();
            Assert.That(context.Data.SelectedNodes[^1].Message, Is.TypeOf<BackgroundJobNotificationChatMessage>());
            Assert.That(service.CanResume(context), Is.False);
            Assert.That(rows.OfType<AssistantCanceledPresentationRow>(), Is.Empty);
            Assert.That(rows.OfType<AssistantTextOutputPresentationRow>().Single(row => row.IsFinal).TextSpan.Content, Is.EqualTo("New reply."));
        }
    }

    [AvaloniaTest]
    public async Task Cancel_WhenBackgroundToolReturnsItsResult_KeepsTheSpillWithoutWakingTheModel()
    {
        var output = string.Concat(Enumerable.Repeat(" sample", 12000));
        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, ct) =>
        {
            execution.TryMoveToBackground();
            // Hold the completed result at the return boundary until Stop cancels the invocation.
            // Unlike a partial result, this goes through the normal automatic spill path.
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return output;
        });
        await using var harness = new TestChatHarness(plugin);
        var root = harness.Root;
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("first", "consent_probe", "{}"))
            : CreateTextSseResponse("Waiting.")));

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Start", []), harness.Assistant);
        await WaitUntilAsync(() => root is { HasForegroundOperation: false, BackgroundJobs.HasActiveJobs: true }, TimeSpan.FromSeconds(5));
        root.Cancel();
        await WaitUntilAsync(() => root is { IsBusy: false, CanChangeBranch: true }, TimeSpan.FromSeconds(5));

        var wake = root.Data.SelectedNodes.Select(node => node.Message).OfType<BackgroundJobNotificationChatMessage>().Single();
        var file = Directory.GetFiles(Path.Combine(root.WorkingDirectory, ToolOutputWriter.OutputDirectoryName)).Single();
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(wake.IsSuccess, Is.True);
        Assert.That(wake.ResultRecord?.Result is ToolContentResult { Blocks: [ToolContentBlock.SpillOutput] }, Is.True);
        Assert.That(wake.Output, Does.Contain(file));
        Assert.That(await File.ReadAllTextAsync(file), Is.EqualTo(output));
        Assert.That(root.PendingInputs.HasPendingWakes, Is.False);
        Assert.That(harness.Requests, Has.Count.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task Cancel_WhenResultsStraddleStop_RecordsBothWithoutRequestingAnotherGeneration()
    {
        await using var root = new RootChatContext(new ChatData(), null);
        var queue = root.PendingInputs;
        var epoch = root.HardCancelEpoch;
        var wake = new ChatBackgroundJobNotification("job", "tool", "done", true, "result", null, DateTimeOffset.UtcNow);

        queue.EnqueueJobResult(wake, epoch);
        root.Cancel();
        queue.EnqueueJobResult(wake with { JobId = "late" }, epoch);

        Assert.That(queue.TakeForInjection().Wakes, Is.Empty);
        var results = queue.TakeNext(canStartTurn: true).Wakes;
        Assert.That(results.Select(result => result.JobId), Is.EqualTo(new[] { "job", "late" }));
        Assert.That(results.All(result => !result.ShouldWakeModel), Is.True);
        Assert.That(queue.HasPendingTurnWork, Is.False);

        queue.EnqueueJobResult(wake, root.HardCancelEpoch);
        Assert.That(queue.TakeForInjection().Wakes, Is.EqualTo(new[] { wake }));
    }

    [AvaloniaTest]
    public async Task RegisterDetachedJobAsync_WhenShutdownWinsAdmission_WaitsForCleanupWithoutHoldingTheTurn()
    {
        await using var root = new RootChatContext(new ChatData(), null);
        root.Data.StartTurn(new UserChatMessage("Read the docs", []));
        var turn = root.Data.SelectedTurns.Single();
        var handoff = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var execution = new TaskCompletionSource<(ToolResultRecord, Exception?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = new CancellationTokenSource();
        var token = stop.Token;
        await using var registration = token.Register(() => canceled.TrySetResult());

        // Archive can close admission while the foreground owner is writing a handoff preview.
        var foreground = root.ExecuteAsync(_ => handoff.Task.Unwrap(), CancellationToken.None);
        var shutdown = root.StopAsync();
        handoff.SetResult(
            root.BackgroundJobs.RegisterDetachedJobAsync(
                root,
                turn,
                "web_extract",
                "Read docs",
                null,
                execution.Task,
                stop,
                Substitute.For<IChatBackgroundJobCompletionHandler>()).AsTask());
        try
        {
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            using var assertions = Assert.EnterMultipleScope();
            Assert.That(shutdown.IsCompleted, Is.False);
            Assert.That(root.BackgroundJobs.ListJobs(), Is.Empty);
            Assert.That(turn.HasActiveBackgroundJobs, Is.False);
        }
        finally
        {
            execution.TrySetCanceled(token);
        }

        await shutdown.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await Assert.ThatAsync(() => foreground, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(root.IsBusy, Is.False);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ManageSubagent_WhenStoppingAtPublication_PersistsTheFirstTurnAndItsReference(bool shouldArchive)
    {
        await using var harness = new TestChatHarness(shouldIncludeEssentialPlugin: true);
        var root = harness.Root;
        var metadata = root.Data.Metadata;
        var stopping = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        root.PropertyChanged += (_, args) =>
        {
            // Close admission at the first instant the sidebar can see the child.
            if (args.PropertyName == nameof(RootChatContext.HasSubagents))
            {
                stopping.TrySetResult(root.StopAsync());
            }
        };
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse((
                "spawn",
                "manage_subagent",
                """{"action":"spawn","title":"Review","prompt":"Check imports"}"""))
            : CreateTextSseResponse("Done")));

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Start", []), harness.Assistant);
        await stopping.Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(5));
        if (shouldArchive)
        {
            await harness.ContextManager.ArchiveAsync(metadata);
            Assert.That(metadata.IsArchived, Is.True);
        }
        else
        {
            await harness.ContextManager.DisposeAsync();
        }

        var storage = new ChatTurnStorage(harness.DbFactory);
        await using var reopened = new RootChatContext(await storage.GetChatContextAsync(metadata), storage);
        var child = reopened.Data.Subagents.Values.Single();
        var tail = await reopened.ResolveSubagentTailAsync(child.Metadata.Id, reopened.Data.SelectedNodes[^1]);
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(child.SelectedTurns, Has.Count.EqualTo(1));
        Assert.That(tail, Is.SameAs(child.SelectedNodes[^1]));
        Assert.That(tail?.MessageKind, Is.EqualTo(ChatMessageKind.Assistant));
    }

    [AvaloniaTest]
    public async Task ManageSubagent_WhenNestedToolExceedsItsBudget_KeepsTheResultInTheParentTurn()
    {
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, ct) =>
        {
            using var budget = execution.BeginForegroundBudget(TimeSpan.Zero);
            started.TrySetResult(execution.IsBackgrounded);
            await release.Task.WaitAsync(ct);
            return "Page content";
        });
        using var harness = new TestChatHarness(plugin, shouldIncludeEssentialPlugin: true);
        harness.ConfigureHandler((number, body, _) =>
        {
            if (number == 1)
            {
                return Task.FromResult(CreateToolBatchSseResponse((
                    "research",
                    "manage_subagent",
                    """{"action":"spawn","prompt":"Read this page","title":"Research","runInBackground":true}""")));
            }

            var input = body.GetProperty("input").ToString();
            if (input.Contains("Parent request", StringComparison.Ordinal)) return Task.FromResult(CreateTextSseResponse("Noted."));
            return Task.FromResult(input.Contains("Page content", StringComparison.Ordinal)
                ? CreateTextSseResponse("Child read the page.")
                : CreateToolBatchSseResponse(("nested", "consent_probe", "{}")));
        });

        var root = harness.Root;
        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Parent request", []), harness.Assistant);
        try
        {
            var isDetached = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(isDetached, Is.False);
            await WaitUntilAsync(() => root is { HasForegroundOperation: false, IsBusy: true }, TimeSpan.FromSeconds(5));
            await harness.ChatService.SubmitMessageAsync(root, new UserChatMessage("Next task", []), harness.Assistant, ChatInputDeliveryMode.Queue);
            Assert.That(root.PendingInputs.WaitingCount, Is.EqualTo(1));
        }
        finally
        {
            release.TrySetResult();
        }

        await WaitUntilAsync(() => root is { IsBusy: false, Data.SelectedTurns.Count: 2 }, TimeSpan.FromSeconds(5));
        var notification = root.Data.SelectedTurns[0].SelectedNodes
            .Select(node => node.Message)
            .OfType<BackgroundJobNotificationChatMessage>()
            .Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.BackgroundJobs.ListJobs().Single().ToolName, Is.EqualTo("manage_subagent"));
            Assert.That(notification.Output, Does.Contain("Child read the page."));
        }
    }

    private sealed class BlockingSteerAttachmentHandler : ModAttachmentHandler<string>
    {
        public override string LocalTypeId => "skill";

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async ValueTask PrepareAsync(
            ModAttachment attachment,
            string payload,
            ModAttachmentPrepareContext context,
            CancellationToken cancellationToken)
        {
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }
}
