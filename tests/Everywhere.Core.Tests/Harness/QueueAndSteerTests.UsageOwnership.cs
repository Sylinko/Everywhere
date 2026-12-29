using Avalonia.Headless.NUnit;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Chat.Permissions;
using Everywhere.Configuration;
using Everywhere.Statistics;
using NSubstitute;

namespace Everywhere.Core.Tests.Harness;

public sealed partial class QueueAndSteerTests
{
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ConsentReview_WhenCardOutlivesTheForeground_UsesTheRequestingTurnAndAssistant(bool shouldEnableAuto)
    {
        using var harness = new TestChatHarness(new SteerTestPlugin(), ToolApprovalMode.Ask);
        var root = harness.Root;
        var state = new PersistentState(new InMemoryKeyValueStorage());
        harness.Services.GetService(typeof(PersistentState)).Returns(state);
        AssignTurnEventIds(harness);
        harness.Settings.SystemAssistant.ToolApproval = new AutoHybridAssistant();
        harness.ConfigureHandler((number, request, _) =>
        {
            if (number == 1) return Task.FromResult(CreateToolBatchSseResponse(("call", "consent_probe", "{}")));
            var isReview = request.GetProperty("input").ToString().Contains("EFFECTIVE_HISTORY", StringComparison.Ordinal);
            return Task.FromResult(isReview ? CreateApprovalDecisionSseResponse("allow") : CreateTextSseResponse("Waiting."));
        });

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Run the tool", []), harness.Assistant);
        var item = await WaitForConsentItemAsync(root, TimeSpan.FromSeconds(5));
        await harness.ChatService.SubmitMessageAsync(root, new UserChatMessage("Progress?", []), harness.Assistant, ChatInputDeliveryMode.Steer);
        await WaitUntilAsync(() => !root.HasForegroundOperation && root.BackgroundJobs.HasActiveJobs, TimeSpan.FromSeconds(10));

        // The card is invoked from the UI, outside the execution flow of the tool.
        var handler = item.ReviewHandler ?? throw new AssertionException("Missing consent review handler.");
        var needsConfirmation = handler.NeedsAutoApprovalConfirmation;
        if (shouldEnableAuto) handler.AcknowledgeAutoApproval();
        var review = shouldEnableAuto
            ? await handler.EnableAutoApprovalAndReviewAsync(CancellationToken.None)
            : await handler.ReviewOnceAsync(CancellationToken.None);
        item.Command.Execute(ConsentDecision.AllowOnce);
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(10));

        var models = harness.Statistics.ReceivedCalls().SelectMany(call => call.GetArguments()).OfType<StatisticsModelInvocationDraft>().ToArray();
        var original = models.First();
        var approval = models.Single(draft => draft.Purpose == StatisticsModelInvocationPurpose.ToolApproval);
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(review.IsAllowed, Is.True);
        Assert.That(needsConfirmation, Is.True);
        Assert.That(state.HasAcknowledgedAutoApproval, Is.EqualTo(shouldEnableAuto));
        Assert.That(harness.Settings.Plugin.ApprovalMode, Is.EqualTo(shouldEnableAuto ? ToolApprovalMode.Auto : ToolApprovalMode.Ask));
        Assert.That(original.TurnEventId, Is.Not.Null);
        Assert.That(approval.TurnEventId, Is.EqualTo(original.TurnEventId));
        Assert.That(approval.AssistantChatNodeId, Is.EqualTo(original.AssistantChatNodeId));
    }

    [AvaloniaTest]
    public async Task QueuedViewImage_WhenSteerOwnsTheForeground_AttributesVisionUsageToTheOriginalCall()
    {
        var releaseTool = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSteer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, token) =>
        {
            execution.TryMoveToBackground();
            await releaseTool.Task.WaitAsync(token);
            return "ready";
        });
        using var harness = new TestChatHarness(plugin, shouldIncludeEssentialPlugin: true);
        var root = harness.Root;
        Directory.CreateDirectory(root.WorkingDirectory);
        await File.WriteAllBytesAsync(Path.Combine(root.WorkingDirectory, "image.png"), Convert.FromBase64String(McpTestServer.Image));
        AssignTurnEventIds(harness);
        harness.Settings.SystemAssistant.ImageUnderstanding = new ManualHybridAssistant
        {
            Assistant = new Assistant
            {
                Configuration = new AdvancedAssistantConfiguration
                {
                    Schema = ModelProviderSchema.GoogleInteractions,
                    Endpoint = "https://fixture.invalid/v1",
                    ModelId = "vision-helper",
                    InputModalities = Modalities.Text | Modalities.Image
                }
            }
        };
        harness.ConfigureHandler(async (number, request, token) =>
        {
            if (request.GetProperty("model").GetString() == "vision-helper")
            {
                return CreateTextSseResponseWithUsage("White square.", 700, 31);
            }

            if (number == 1)
            {
                return CreateToolBatchSseResponse(
                    ("prepare", "consent_probe", "{}"),
                    ("inspect", "view_image", """{"paths":["image.png"],"prompt":"Describe it."}"""));
            }

            if (number == 2) return CreateTextSseResponseWithUsage("Waiting.", 31, 6);
            if (number == 3) await releaseSteer.Task.WaitAsync(token);
            return CreateTextSseResponse("Noted.");
        });

        // Keep the new foreground generation active while the original queued call starts.
        try
        {
            await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Inspect the image", []), harness.Assistant);
            await WaitUntilAsync(() => !root.HasForegroundOperation && root.BackgroundJobs.ActiveJobs.Count == 2, TimeSpan.FromSeconds(10));
            await harness.ChatService.SubmitMessageAsync(root, new UserChatMessage("Progress?", []), harness.Assistant, ChatInputDeliveryMode.Steer);
            await WaitUntilAsync(() => harness.Requests.Count == 3, TimeSpan.FromSeconds(10));
            releaseTool.TrySetResult();
            await WaitUntilAsync(() => !root.BackgroundJobs.HasActiveJobs, TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseTool.TrySetResult();
            releaseSteer.TrySetResult();
        }

        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(10));
        var drafts = harness.Statistics.ReceivedCalls().SelectMany(call => call.GetArguments()).ToArray();
        var models = drafts.OfType<StatisticsModelInvocationDraft>().ToArray();
        var original = models.First();
        var tool = drafts.OfType<StatisticsToolInvocationDraft>().Single(draft => draft.FunctionName == "view_image");
        var vision = models.Single(draft => draft.ModelId == "vision-helper");
        var replies = root.Data.SelectedNodes.Select(node => node.Message).OfType<AssistantChatMessage>().ToArray();
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(original.TurnEventId, Is.Not.Null);
        Assert.That(tool.ModelInvocationEventId, Is.EqualTo(original.Id));
        Assert.That(tool.TurnEventId, Is.EqualTo(original.TurnEventId));
        Assert.That(vision.TurnEventId, Is.EqualTo(original.TurnEventId));
        Assert.That(vision.AssistantChatNodeId, Is.EqualTo(original.AssistantChatNodeId));
        Assert.That(replies.Sum(reply => reply.UsageDetails.TotalTokenCount), Is.EqualTo(37));
        await harness.Statistics.Received(1).CompleteModelInvocationAsync(
            vision.Id,
            Arg.Is<ChatUsageDetails>(usage => usage.TotalTokenCount == 731),
            Arg.Any<DateTimeOffset>(),
            true,
            false,
            null,
            Arg.Any<CancellationToken>());
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Steer_WhenAnotherToolIsRunning_AttributesEachCallAndReviewToItsOwnMessage(bool isDirect)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, token) =>
        {
            if (started.TrySetResult())
            {
                if (isDirect)
                {
                    execution.TryMoveToBackground();
                }

                await release.Task.WaitAsync(token);
            }

            return "Done.";
        });
        await using var harness = new TestChatHarness(plugin, ToolApprovalMode.Auto);
        var root = harness.Root;
        var turnIds = AssignTurnEventIds(harness);
        ConfigureSteeredTool(harness);

        try
        {
            await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Start", []), harness.Assistant);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (isDirect)
            {
                await WaitUntilAsync(() => !root.HasForegroundOperation && root.BackgroundJobs.HasActiveJobs, TimeSpan.FromSeconds(5));
            }

            // The new call and its Auto approval cannot run until the first job releases its place.
            var steer = new UserChatMessage("Run another tool", []);
            await harness.ChatService.SubmitMessageAsync(root, steer, harness.Assistant, ChatInputDeliveryMode.Steer);
            await WaitUntilAsync(() => root.BackgroundJobs.ActiveJobs.Count == 2 && !root.HasForegroundOperation, TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.TrySetResult();
        }

        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(10));
        Assert.That(turnIds, Has.Count.EqualTo(2));
        AssertToolOwnership(harness, turnIds);
    }

    [AvaloniaTest]
    public async Task Resume_WhenSeveralSteersWerePaused_AttributesNewWorkToTheLastMessage()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new SteerTestPlugin(onConsentTool: async (_, _, token) =>
        {
            if (started.TrySetResult())
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return "Done.";
        });
        await using var harness = new TestChatHarness(plugin, ToolApprovalMode.Auto);
        var root = harness.Root;
        var turnIds = AssignTurnEventIds(harness);
        ConfigureSteeredTool(harness);

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Start", []), harness.Assistant);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        foreach (var text in new[] { "Change of plan", "Run another tool" })
        {
            await harness.ChatService.SubmitMessageAsync(root, new UserChatMessage(text, []), harness.Assistant, ChatInputDeliveryMode.Queue);
        }

        root.Cancel();
        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));
        foreach (var pending in root.PendingInputs.WaitingItems)
        {
            Assert.That(root.PendingInputs.TryToggleDeliveryMode(pending.Id, out var mode), Is.True);
            Assert.That(mode, Is.EqualTo(ChatInputDeliveryMode.Steer));
        }

        // The composer resumes the conversation, not just the pending queue.
        var firstResumedRequestIndex = harness.Requests.Count;
        harness.ChatService.Resume(root);
        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(10));
        Assert.That(turnIds, Has.Count.EqualTo(3));

        var input = harness.Requests[firstResumedRequestIndex].GetProperty("input").ToString();
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(input, Does.Contain("Change of plan").And.Contain("Run another tool"));
        AssertToolOwnership(harness, [turnIds[0], turnIds[^1]]);
    }

    [AvaloniaTest]
    public async Task Resume_WhenTheSteerWasAlreadyDelivered_KeepsItsEventThroughTheStoppedJobNotice()
    {
        var answering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, token) =>
        {
            execution.TryMoveToBackground();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return "Unreachable";
        });
        await using var harness = new TestChatHarness(plugin);
        var root = harness.Root;
        var turnIds = AssignTurnEventIds(harness);
        harness.ConfigureHandler(async (number, _, token) =>
        {
            if (number == 1) return CreateToolBatchSseResponse(("start", "consent_probe", "{}"));
            if (number == 3)
            {
                answering.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            if (number == 4) return CreateToolBatchSseResponse(("after", "serial_probe", "{}"));
            return CreateTextSseResponse("Done.");
        });

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Start", []), harness.Assistant);
        await WaitUntilAsync(() => !root.HasForegroundOperation && root.BackgroundJobs.HasActiveJobs, TimeSpan.FromSeconds(5));
        await harness.ChatService.SubmitMessageAsync(root, new UserChatMessage("Check progress", []), harness.Assistant, ChatInputDeliveryMode.Steer);
        await answering.Task.WaitAsync(TimeSpan.FromSeconds(5));
        root.Cancel();
        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));
        Assert.That(root.PendingInputs.WaitingCount, Is.Zero);
        Assert.That(root.Data.SelectedNodes[^1].Message, Is.TypeOf<BackgroundJobNotificationChatMessage>());

        harness.ChatService.Resume(root);
        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));
        var drafts = harness.Statistics.ReceivedCalls().SelectMany(call => call.GetArguments()).ToArray();
        var requests = drafts.OfType<StatisticsModelInvocationDraft>().Skip(2).ToArray();
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(turnIds, Has.Count.EqualTo(2));
        Assert.That(requests, Has.Length.EqualTo(3));
        Assert.That(requests.Select(request => request.TurnEventId), Is.All.EqualTo(turnIds[1]));
        Assert.That(drafts.OfType<StatisticsToolInvocationDraft>().Select(tool => tool.TurnEventId), Is.EqualTo(turnIds));
    }

    [AvaloniaTest]
    public async Task Continue_WhenSwitchingBackFromRetry_UsesTheOriginalResponseEvent()
    {
        await using var harness = new TestChatHarness();
        var root = harness.Root;
        var turnIds = AssignTurnEventIds(harness);
        harness.ConfigureHandler((_, _, _) => Task.FromResult(CreateTextSseResponse("Done.")));
        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Start", []), harness.Assistant);
        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));
        var turn = root.Data.SelectedTurns.Single();
        var original = turn.SelectedNodes[^1];
        harness.ChatService.Retry(root, original);
        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));

        // A second click targeting the now hidden response must not start another branch.
        harness.ChatService.Retry(root, original);
        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));
        Assert.That(turn.UserNode.ChoiceCount, Is.EqualTo(2));
        Assert.That(await root.SelectChildAsync(turn.UserNode, original), Is.True);

        harness.ChatService.Continue(root, original);
        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));
        var requests = harness.Statistics.ReceivedCalls()
            .SelectMany(call => call.GetArguments())
            .OfType<StatisticsModelInvocationDraft>()
            .ToArray();
        Assert.That(turnIds, Has.Count.EqualTo(2));
        Assert.That(requests.Select(request => request.TurnEventId), Is.EqualTo(new[] { turnIds[0], turnIds[1], turnIds[0] }));
    }

    private static void ConfigureSteeredTool(TestChatHarness harness)
    {
        harness.Settings.SystemAssistant.ToolApproval = new AutoHybridAssistant();
        var hasRequestedFollowUp = false;
        harness.ConfigureHandler((number, request, _) =>
        {
            var input = request.GetProperty("input").ToString();
            if (input.Contains("EFFECTIVE_HISTORY", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateApprovalDecisionSseResponse("allow"));
            }

            if (number == 1)
            {
                return Task.FromResult(CreateToolBatchSseResponse(("first", "consent_probe", "{}")));
            }

            if (!hasRequestedFollowUp && input.Contains("Run another tool", StringComparison.Ordinal))
            {
                hasRequestedFollowUp = true;
                return Task.FromResult(CreateToolBatchSseResponse(("next", "consent_probe", "{}")));
            }

            return Task.FromResult(CreateTextSseResponse("Noted."));
        });
    }

    private static void AssertToolOwnership(TestChatHarness harness, IReadOnlyList<Guid> expected)
    {
        var drafts = harness.Statistics.ReceivedCalls().SelectMany(call => call.GetArguments()).ToArray();
        var models = drafts.OfType<StatisticsModelInvocationDraft>().ToArray();
        var tools = drafts.OfType<StatisticsToolInvocationDraft>().ToArray();
        var reviews = models.Where(model => model.Purpose == StatisticsModelInvocationPurpose.ToolApproval);
        var requests = tools.Select(tool => models.Single(model => model.Id == tool.ModelInvocationEventId)).ToArray();
        // Completion of the first job may schedule a fresh foreground operation.
        // Its model requests still belong to the last delivered Steer.
        var followUps = models
            .Where(model => model.Purpose == StatisticsModelInvocationPurpose.ChatResponse)
            .SkipWhile(model => model.Id != requests[^1].Id)
            .Skip(1);

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(requests.Select(request => request.TurnEventId), Is.EqualTo(expected));
        Assert.That(tools.Select(tool => tool.TurnEventId), Is.EqualTo(expected));
        Assert.That(reviews.Select(review => review.TurnEventId), Is.EqualTo(expected));
        Assert.That(followUps.Select(model => model.TurnEventId), Is.Not.Empty.And.All.EqualTo(expected[^1]));
    }

    private static List<Guid> AssignTurnEventIds(TestChatHarness harness)
    {
        var ids = new List<Guid>();
        harness.Statistics.RecordTurnAsync(
                Arg.Any<ChatData>(),
                Arg.Any<ChatMessageNode?>(),
                Arg.Any<StatisticsTurnKind>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var id = Guid.NewGuid();
                ids.Add(id);
                return Task.FromResult<Guid?>(id);
            });
        return ids;
    }
}
