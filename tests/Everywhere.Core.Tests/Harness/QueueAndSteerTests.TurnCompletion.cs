using System.Net;
using Avalonia.Headless.NUnit;
using Everywhere.Chat;
using Everywhere.Statistics;
using NSubstitute;

namespace Everywhere.Core.Tests.Harness;

public sealed partial class QueueAndSteerTests
{
    [AvaloniaTest]
    public async Task TurnCompleted_AfterToolCycle_ReusesLastRequestAndAppendsOnlyTheNewReplyAndPrivatePrompt()
    {
        using var harness = new TestChatHarness(new SteerTestPlugin());
        harness.ConfigureHandler((requestNumber, _, _) =>
        {
            return Task.FromResult(requestNumber switch
            {
                1 => CreateToolBatchSseResponse(("probe", "serial_probe", "{}")),
                2 => CreateTextSseResponseWithUsage("Final reply", 40, 5),
                _ => CreateTextSseResponseWithUsage("Suggestion", 60, 3)
            });
        });

        var root = harness.Root;
        var result = new TaskCompletionSource<(ChatTurnCompletion Turn, bool IsBusy, string? Reply)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ChatService.TurnCompleted += async (turn, token) =>
        {
            var isBusy = turn.Context.IsBusy;
            var reply = await turn.CompleteAsync("Private prompt", token);
            result.TrySetResult((turn, isBusy, reply));
        };

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Run a probe", []), harness.Assistant);
        var completed = await result.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(harness.Requests, Has.Count.EqualTo(3));
        var main = harness.Requests[1];
        var followUp = harness.Requests[2];
        var prefix = main.GetProperty("input").EnumerateArray().Select(step => step.GetRawText()).ToArray();
        var steps = followUp.GetProperty("input").EnumerateArray().ToArray();
        var assistant = (AssistantChatMessage)completed.Turn.AssistantNode.Message;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(completed.Turn.Context, Is.SameAs(root));
            Assert.That(completed.Turn.AssistantNode, Is.SameAs(root.Data.SelectedNodes[^1]));
            Assert.That(completed.IsBusy, Is.False);
            Assert.That(completed.Reply, Is.EqualTo("Suggestion"));
            Assert.That(
                followUp.GetProperty("system_instruction").GetString(),
                Is.EqualTo(main.GetProperty("system_instruction").GetString()));
            Assert.That(
                followUp.GetProperty("tools").GetRawText(),
                Is.EqualTo(main.GetProperty("tools").GetRawText()));
            Assert.That(followUp.GetProperty("generation_config").GetProperty("tool_choice").GetString(), Is.EqualTo("none"));
            Assert.That(steps, Has.Length.EqualTo(prefix.Length + 2));
            Assert.That(steps.Take(prefix.Length).Select(step => step.GetRawText()), Is.EqualTo(prefix));
            Assert.That(steps[^2].GetProperty("type").GetString(), Is.EqualTo("model_output"));
            Assert.That(steps[^2].GetProperty("content")[0].GetProperty("text").GetString(), Is.EqualTo("Final reply"));
            Assert.That(steps[^1].GetProperty("type").GetString(), Is.EqualTo("user_input"));
            Assert.That(steps[^1].GetProperty("content")[0].GetProperty("text").GetString(), Is.EqualTo("Private prompt"));
            Assert.That(root.Data.SelectedNodes, Has.Count.EqualTo(3));
            Assert.That(assistant.ToString(), Is.EqualTo("Final reply"));
            Assert.That(assistant.UsageDetails.TotalTokenCount, Is.EqualTo(45));
        }

        var invocation = harness.Statistics.ReceivedCalls()
            .SelectMany(call => call.GetArguments())
            .OfType<StatisticsModelInvocationDraft>()
            .Single(draft => draft.Purpose == StatisticsModelInvocationPurpose.TurnCompletion);
        Assert.That(invocation.AssistantChatNodeId, Is.EqualTo(completed.Turn.AssistantNode.Id));
        await harness.Statistics.Received(1).CompleteModelInvocationAsync(
            invocation.Id,
            Arg.Is<ChatUsageDetails>(usage => usage.TotalTokenCount == 63),
            Arg.Any<DateTimeOffset>(),
            true,
            false,
            null,
            Arg.Any<CancellationToken>());
    }

    [AvaloniaTest]
    public async Task TurnCompleted_WhenFinalAttemptOnlyHasReasoningAndWhitespace_SkipsPrivateRequests()
    {
        using var harness = new TestChatHarness(new SteerTestPlugin());
        harness.ConfigureHandler((requestNumber, _, _) =>
        {
            // Text preceding a tool call belongs to an earlier attempt on the same assistant node.
            var response = requestNumber == 1
                ? BuildSse([
                    """{"event_type":"step.start","index":0,"step":{"type":"model_output","content":[{"type":"text","text":"Checking"}]}}""",
                    """{"event_type":"step.stop","index":0}""",
                    """{"event_type":"step.start","index":1,"step":{"type":"function_call","id":"probe","name":"serial_probe","arguments":{}}}""",
                    """{"event_type":"step.stop","index":1}""",
                    """{"event_type":"interaction.completed","interaction":{"status":"requires_action"}}"""
                ])
                : BuildSse([
                    """{"event_type":"step.start","index":0,"step":{"type":"thought","summary":[{"type":"text","text":"Thinking"}],"signature":"sig"}}""",
                    """{"event_type":"step.stop","index":0}""",
                    """{"event_type":"step.start","index":1,"step":{"type":"model_output","content":[{"type":"text","text":"   "}]}}""",
                    """{"event_type":"step.stop","index":1}""",
                    """{"event_type":"interaction.completed","interaction":{"status":"completed"}}"""
                ]);
            return Task.FromResult(response);
        });

        var root = harness.Root;
        var wasNotified = false;
        harness.ChatService.TurnCompleted += async (turn, token) =>
        {
            wasNotified = true;
            await turn.CompleteAsync("Private prompt", token);
        };

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Run a probe", []), harness.Assistant);
        await WaitUntilAsync(() => !root.Reference.IsActive, TimeSpan.FromSeconds(5));

        var assistant = (AssistantChatMessage)root.Data.SelectedNodes[^1].Message;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(assistant.Error, Is.Null);
            Assert.That(assistant.ToString(), Is.EqualTo("Checking"));
            Assert.That(wasNotified, Is.False);
            Assert.That(harness.Requests, Has.Count.EqualTo(2));
        }
    }

    [AvaloniaTest]
    [TestCase(ChatInputDeliveryMode.Queue)]
    [TestCase(ChatInputDeliveryMode.Steer)]
    public async Task TurnCompleted_WhenOlderInputIsPaused_NotifiesOnlyForTheNewReply(ChatInputDeliveryMode mode)
    {
        await using var harness = new TestChatHarness();
        var root = harness.Root;
        var pending = root.PendingInputs.Enqueue(new UserChatMessage("Later", []), mode, harness.Assistant);
        root.Cancel();

        var completed = new List<ChatMessageNode>();
        harness.ConfigureHandler((_, _, _) => Task.FromResult(CreateTextSseResponse("Final reply")));
        harness.ChatService.TurnCompleted += (turn, _) =>
        {
            completed.Add(turn.AssistantNode);
            return Task.CompletedTask;
        };

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("New request", []), harness.Assistant);
        await WaitUntilAsync(() => !root.Reference.IsActive, TimeSpan.FromSeconds(5));

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(completed, Is.EqualTo(new[] { root.Data.SelectedNodes[^1] }));
        Assert.That(harness.Requests, Has.Count.EqualTo(1));
        Assert.That(root.PendingInputs.IsDrainPaused, Is.True);
        Assert.That(root.PendingInputs.WaitingItems.Single(), Is.SameAs(pending));
    }

    [AvaloniaTest]
    public async Task TurnCompleted_WhenChatIsNotCurrent_CompletesAgainstTheOriginalConversation()
    {
        using var harness = new TestChatHarness();
        var root = harness.Root;
        var service = (IChatService)harness.ChatService;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<(RootChatContext Context, string? Reply)>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ConfigureHandler(async (requestNumber, _, token) =>
        {
            await release.Task.WaitAsync(token);
            return CreateTextSseResponse(requestNumber == 1 ? "Original reply" : "Suggestion");
        });
        service.TurnCompleted += async (turn, token) =>
        {
            result.SetResult((turn.Context, await turn.CompleteAsync("Private prompt", token)));
        };

        await service.SendMessageAsync(root, new UserChatMessage("First message", []), harness.Assistant);
        var next = harness.ContextManager.CreateChat(isTemporary: true);
        release.SetResult();
        var completed = await result.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(completed.Context, Is.SameAs(root));
            Assert.That(completed.Reply, Is.EqualTo("Suggestion"));
            Assert.That(root.Data.SelectedNodes[^1].Message.ToString(), Is.EqualTo("Original reply"));
            Assert.That(harness.ContextManager.Current, Is.SameAs(next));
            Assert.That(next.Data.HasHistory, Is.False);
        }
    }

    [AvaloniaTest]
    public async Task TurnCompleted_WhileFollowUpIsPending_AllowsStableSyncButDrainsOnShutdown()
    {
        using var harness = new TestChatHarness();
        var root = harness.Root;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        root.Idle += (_, _) => idle.TrySetResult();
        harness.ConfigureHandler(async (requestNumber, _, token) =>
        {
            if (requestNumber == 2)
            {
                started.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return CreateTextSseResponse("Visible reply");
        });
        harness.ChatService.TurnCompleted += async (turn, token) =>
        {
            try
            {
                await turn.CompleteAsync("Private prompt", token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                canceled.SetResult();
                await release.Task;
            }
        };

        try
        {
            await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Test", []), harness.Assistant);
            await Task.WhenAll(started.Task, idle.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(harness.ContextManager.HasRunningWork(root.Data.Metadata), Is.False);
            var admission = root.TryDeferWorkWhenIdle() ?? throw new AssertionException("The finished turn must be ready to sync.");
            admission.SetResult();

            var stop = root.StopAsync();
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(stop.IsCompleted, Is.False);
            Assert.That(root.Reference.IsActive, Is.True);
            release.SetResult();
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(root.Reference.IsActive, Is.False);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task TurnCompleted_WhenModelCallsToolOrFails_DoesNotExecuteToolsRetryOrChangeVisibleAnswer()
    {
        var toolCalls = 0;
        using var harness = new TestChatHarness(new SteerTestPlugin(onSerialTool: () =>
        {
            toolCalls++;
            return "unexpected";
        }));
        harness.Assistant.RequestMaxRetries = 2;
        harness.ConfigureHandler((requestNumber, _, _) =>
        {
            return Task.FromResult(requestNumber switch
            {
                1 => CreateTextSseResponse("Visible answer"),
                2 => CreateToolBatchSseResponse(("disabled", "serial_probe", "{}")),
                _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            });
        });

        var root = harness.Root;
        var replies = new List<string?>();
        harness.ChatService.TurnCompleted += async (turn, token) =>
        {
            replies.Add(await turn.CompleteAsync("First subscriber", token));
        };
        harness.ChatService.TurnCompleted += async (turn, token) =>
        {
            replies.Add(await turn.CompleteAsync("Second subscriber", token));
        };

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Read only", []), harness.Assistant);
        await WaitUntilAsync(() => !root.Reference.IsActive, TimeSpan.FromSeconds(5));

        var assistant = (AssistantChatMessage)root.Data.SelectedNodes[^1].Message;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(replies, Has.Count.EqualTo(2));
            Assert.That(replies, Is.All.Null);
            Assert.That(harness.Requests, Has.Count.EqualTo(3));
            Assert.That(toolCalls, Is.Zero);
            Assert.That(assistant.Error, Is.Null);
            Assert.That(assistant.ToString(), Is.EqualTo("Visible answer"));
        }
    }

    [AvaloniaTest]
    public async Task TurnCompleted_WhenNextTurnStarts_CancelsInFlightRequestWithoutBlockingTheNextTurn()
    {
        using var harness = new TestChatHarness();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ConfigureHandler(async (requestNumber, _, token) =>
        {
            if (requestNumber == 2)
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return CreateTextSseResponse(requestNumber == 1 ? "First reply" : "Second reply");
        });

        var root = harness.Root;
        harness.ChatService.TurnCompleted += OnTurnCompletedAsync;
        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("First message", []), harness.Assistant);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        harness.ChatService.TurnCompleted -= OnTurnCompletedAsync;
        var accepted = await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Next message", []), harness.Assistant);
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => !root.HasWork, TimeSpan.FromSeconds(5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accepted, Is.True);
            Assert.That(harness.Requests, Has.Count.EqualTo(3));
            Assert.That(harness.Requests[2].GetProperty("input").ToString(), Does.Not.Contain("Private prompt"));
            Assert.That(root.Data.SelectedNodes[^1].Message.ToString(), Is.EqualTo("Second reply"));
        }

        async Task OnTurnCompletedAsync(ChatTurnCompletion turn, CancellationToken token)
        {
            try
            {
                await turn.CompleteAsync("Private prompt", token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                canceled.TrySetResult();
            }
        }
    }
}