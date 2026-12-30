using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Everywhere.AI;
using Everywhere.Automation;
using Everywhere.Chat;
using Everywhere.Chat.Permissions;
using Everywhere.Core.I18N;
using Everywhere.Core.Tests.Chat;
using Everywhere.Core.Tests.ProcessIsolation;
using Everywhere.I18N;
using Everywhere.ProcessIsolation.Rpc;
using Everywhere.Statistics;
using Everywhere.Storage;
using Everywhere.Views;
using NSubstitute;

namespace Everywhere.Core.Tests.Harness;

partial class QueueAndSteerTests
{
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task SubagentSidebar_WhenStoppingALiveFollowUp_LeavesTheParentAbleToReply(bool shouldDetach)
    {
        await using var harness = new TestChatHarness(shouldIncludeEssentialPlugin: true);
        var root = harness.Root;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ConfigureHandler(async (number, body, token) =>
        {
            if (number == 1)
            {
                return CreateToolBatchSseResponse((
                    "spawn",
                    "manage_subagent",
                    """{"action":"spawn","title":"Check dependencies","prompt":"Review package versions"}"""));
            }
            if (number == 2) return CreateTextSseResponse("Versions match.");
            if (number == 4)
            {
                var args = JsonSerializer.Serialize(new
                {
                    action = "continue",
                    agentId = root.Data.Subagents.Keys.Single(),
                    prompt = "Check the lockfile too",
                    runInBackground = shouldDetach
                });
                return CreateToolBatchSseResponse(("follow-up", "manage_subagent", args));
            }

            if (!body.GetProperty("input").ToString().Contains("Parent request", StringComparison.Ordinal))
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return CreateTextSseResponse("Parent reply");
        });

        var sidebar = new ChatSubagentSidebar { ChatContext = root };
        var window = ChatTurnRenderTests.CreateWindow(sidebar, 340, 520);
        try
        {
            window.Show();
            var history = await OpenFirstSubagentAsync(harness, sidebar);

            await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Continue checking", []), harness.Assistant);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => root.BackgroundJobs.HasActiveJobs == shouldDetach &&
                history.ItemsView.OfType<ChatMessagePresentationRow>().Count() == 2 &&
                sidebar.GetVisualDescendants().OfType<Button>().Any(IsStopButton), TimeSpan.FromSeconds(5));
            Assert.That(sidebar.GetVisualDescendants().OfType<ChatMessageItemsControl>().Single(), Is.SameAs(history));

            if (shouldDetach)
            {
                // Closing the tab releases the view, not the background invocation it displays.
                window.Content = null;
                var child = root.GetSubagent(root.Data.Subagents.Keys.Single());
                Assert.That(child.IsBusy, Is.True);
                sidebar = new ChatSubagentSidebar { ChatContext = root };
                sidebar.OpenSubagent(child);
                window.Content = sidebar;
                await WaitUntilAsync(() => sidebar.GetVisualDescendants().OfType<Button>().Any(IsStopButton), TimeSpan.FromSeconds(5));
            }

            var stop = sidebar.GetVisualDescendants().OfType<Button>().Single(IsStopButton);
            stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(root.Data.SelectedNodes[^1].Message.ToString(), Does.Contain("Parent reply"));
                Assert.That(root.Data.SelectedNodes.Count(node => node.Message is BackgroundJobNotificationChatMessage),
                    Is.EqualTo(shouldDetach ? 1 : 0));
                Assert.That(stop.IsVisible, Is.False);
                if (shouldDetach)
                {
                    var job = root.BackgroundJobs.ListJobs().Single();
                    Assert.That(job.Status, Is.EqualTo("canceled"));
                    Assert.That(job.ErrorMessage, Is.EqualTo("Stopped."));
                }
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static bool IsStopButton(Button button) => button.IsEffectivelyVisible && button.Classes.Contains("Stop");

    [AvaloniaTest]
    public async Task SubagentSidebar_WhenPreviousJobIsSaving_StopsOnlyTheCurrentFollowUp()
    {
        await using var harness = new TestChatHarness(shouldIncludeEssentialPlugin: true);
        var root = harness.Root;
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The first turn has released the child slot, but its job is still finishing.
        harness.Statistics.CompleteToolInvocationAsync(
                Arg.Any<Guid>(),
                Arg.Any<StatisticsToolInvocationStatus>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => saving.TrySetResult() ? release.Task : Task.CompletedTask);
        var parentRequests = 0;
        harness.ConfigureHandler(async (_, body, token) =>
        {
            var input = body.GetProperty("input").ToString();
            if (!input.Contains("Parent request", StringComparison.Ordinal))
            {
                if (input.Contains("Check lockfile", StringComparison.Ordinal))
                {
                    started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }

                return CreateTextSseResponse("Dependencies checked.");
            }

            switch (++parentRequests)
            {
                case 1:
                    return CreateToolBatchSseResponse((
                        "spawn",
                        "manage_subagent",
                        """{"action":"spawn","title":"Review","prompt":"Check dependencies","runInBackground":true}"""));
                case 2:
                    await saving.Task.WaitAsync(token);
                    var agentId = root.Data.Subagents.Keys.Single();
                    var args = JsonSerializer.Serialize(new { action = "continue", agentId, prompt = "Check lockfile" });
                    return CreateToolBatchSseResponse(("follow", "manage_subagent", args));
                default:
                    return CreateTextSseResponse("Noted.");
            }
        });

        var sidebar = new ChatSubagentSidebar { ChatContext = root };
        var window = ChatTurnRenderTests.CreateWindow(sidebar, 340, 520);
        try
        {
            window.Show();
            await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Parent request", []), harness.Assistant);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var previous = root.BackgroundJobs.ActiveJobs.Single();
            var child = root.GetSubagent(root.Data.Subagents.Keys.Single());
            await WaitUntilAsync(() => sidebar.GetVisualDescendants().OfType<Button>().Any(IsStopButton), TimeSpan.FromSeconds(5));
            var stop = sidebar.GetVisualDescendants().OfType<Button>().Single(IsStopButton);
            stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(previous.IsStopRequested, Is.False);
            await WaitUntilAsync(() => !child.IsBusy, TimeSpan.FromSeconds(5));
            var reply = (AssistantChatMessage)child.Data.SelectedNodes[^1].Message;
            Assert.That(reply.IsCanceled, Is.True);
        }
        finally
        {
            release.TrySetResult();
            window.Close();
        }

        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));
        Assert.That(root.BackgroundJobs.ListJobs().Single().IsSuccess, Is.True);
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task SubagentSidebar_WhenFollowUpEndsBeforeGeneration_ShowsTheOutcomeInTheOpenHistory(
        bool shouldCancel,
        bool shouldStopAtAdmission)
    {
        await using var harness = new TestChatHarness(shouldIncludeEssentialPlugin: true);
        var root = harness.Root;
        harness.ConfigureHandler((number, _, _) =>
        {
            if (number == 1)
            {
                return Task.FromResult(CreateToolBatchSseResponse((
                    "spawn",
                    "manage_subagent",
                    """{"action":"spawn","title":"Review","prompt":"Check imports"}""")));
            }
            if (number == 4)
            {
                var agentId = root.Data.Subagents.Keys.Single();
                var args = JsonSerializer.Serialize(new { action = "continue", agentId, prompt = "Check exports" });
                return Task.FromResult(CreateToolBatchSseResponse(("continue", "manage_subagent", args)));
            }

            return Task.FromResult(CreateTextSseResponse("Acknowledged"));
        });

        var sidebar = new ChatSubagentSidebar { ChatContext = root };
        var window = ChatTurnRenderTests.CreateWindow(sidebar, 340, 520);
        try
        {
            window.Show();
            var history = await OpenFirstSubagentAsync(harness, sidebar);
            var child = root.GetSubagent(root.Data.Subagents.Keys.Single());
            if (shouldStopAtAdmission)
            {
                // Let the UI process the click after IsBusy, before the serial domain can
                // publish the new turn and its reference on the parent tool card.
                child.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName != nameof(child.IsBusy) || !child.IsBusy) return;

                    Dispatcher.UIThread.Invoke(() =>
                    {
                        var stop = sidebar.GetVisualDescendants().OfType<Button>().Single(IsStopButton);
                        stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }, DispatcherPriority.Background);
                };
            }
            else if (shouldCancel)
            {
                // Stop as the new reply is appended, before the model session can start.
                child.Data.BranchChanged += (_, _) =>
                {
                    if (child.Data.SelectedNodes[^1].Message is AssistantChatMessage) child.Cancel();
                };
            }
            else
            {
                // The dedicated assistant has no model ID, so only the follow-up fails.
                harness.Settings.SystemAssistant.Subagent = new ManualHybridAssistant();
            }

            await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Continue checking", []), harness.Assistant);
            await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));
            var reply = child.Data.SelectedNodes[^1];
            Assert.That(child.Data.SelectedTurns, Has.Count.EqualTo(2));
            await WaitUntilAsync(() => shouldCancel
                ? history.ItemsView.OfType<AssistantCanceledPresentationRow>().Any(row => row.AssistantNode == reply)
                : history.ItemsView.OfType<AssistantErrorPresentationRow>().Any(row => row.AssistantNode == reply),
                TimeSpan.FromSeconds(5));
            Assert.That(sidebar.GetVisualDescendants().OfType<ChatMessageItemsControl>().Single(), Is.SameAs(history));
            if (shouldStopAtAdmission)
            {
                Assert.That(root.Data.SelectedNodes[^1].Message.ToString(), Does.Contain("Acknowledged"));
                Assert.That(harness.Logs, Has.None.Contains("Error invoking tool"));
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task<ChatMessageItemsControl> OpenFirstSubagentAsync(TestChatHarness harness, ChatSubagentSidebar sidebar)
    {
        var root = harness.Root;
        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Parent request", []), harness.Assistant);
        await WaitUntilAsync(() => !root.IsBusy && harness.Requests.Count == 3, TimeSpan.FromSeconds(5));
        var list = sidebar.FindControl<ItemsControl>("Agents") ?? throw new AssertionException("Missing agent list.");
        var open = list.GetVisualDescendants().OfType<Button>().Single(button => button.IsEffectivelyVisible);
        open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntilAsync(() => sidebar.GetVisualDescendants().OfType<ChatMessageItemsControl>()
            .Any(items => items.ItemsView.OfType<ChatMessagePresentationRow>().Count() == 1), TimeSpan.FromSeconds(5));
        return sidebar.GetVisualDescendants().OfType<ChatMessageItemsControl>().Single();
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ManageSubagent_WhenQueuedBehindAnotherTool_OnlyExplicitBackgroundingReleasesTheNextCall(bool runInBackground)
    {
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, token) =>
        {
            execution.TryMoveToBackground();
            await releaseFirst.Task.WaitAsync(token);
            return "Ready";
        });
        await using var harness = new TestChatHarness(plugin, shouldIncludeEssentialPlugin: true);
        var root = harness.Root;
        harness.ConfigureHandler(async (number, body, token) =>
        {
            if (number == 1)
            {
                var args = JsonSerializer.Serialize(new { action = "spawn", title = "Write", prompt = "Write the report", runInBackground });
                return CreateToolBatchSseResponse(
                    ("first", "consent_probe", "{}"),
                    ("writer", "manage_subagent", args),
                    ("reader", "serial_probe", "{}"));
            }

            if (body.GetProperty("input").ToString().Contains("Parent request", StringComparison.Ordinal))
            {
                return CreateTextSseResponse("Noted.");
            }

            childStarted.TrySetResult();
            await finishChild.Task.WaitAsync(token);
            return CreateTextSseResponse("Report ready.");
        });

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Parent request", []), harness.Assistant);
        try
        {
            await WaitUntilAsync(() => !root.HasForegroundOperation && root.BackgroundJobs.ActiveJobs.Count == 3, TimeSpan.FromSeconds(5));
            var reader = root.BackgroundJobs.ActiveJobs.Single(job => job.ToolName == "serial_probe");
            var queued = GetSubagentActivities(root).Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reader.IsQueued, Is.True);
                Assert.That(queued.Title, Is.EqualTo("Write"));
                Assert.That(queued.Agent, Is.Null);
                Assert.That(queued.Details.Last().TextKey.ToString(), Is.EqualTo(LocaleKey.ChatSubagentActivity_Queued.I18N()));
            }

            releaseFirst.TrySetResult();
            await childStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (runInBackground)
            {
                await WaitUntilAsync(() => reader.IsCompleted, TimeSpan.FromSeconds(5));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(reader.IsQueued, Is.EqualTo(!runInBackground));
                Assert.That(GetSubagentActivities(root).Single().Agent, Is.SameAs(root.Data.Subagents.Values.Single().Metadata));
            }
        }
        finally
        {
            releaseFirst.TrySetResult();
            finishChild.TrySetResult();
        }

        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));
        Assert.That(root.BackgroundJobs.ListJobs().All(job => job.IsSuccess), Is.True);
    }

    [AvaloniaTest]
    public async Task ManageSubagent_WhenContinuingInBackground_SharesNewApprovalAndKeepsTheBranchUntilDelivery()
    {
        var plugin = new SteerTestPlugin(onConsentTool: (_, execution, _) => Task.FromResult($"approved as {execution.ApprovalMode}"));
        await using var harness = new TestChatHarness(plugin, shouldIncludeEssentialPlugin: true);
        var root = harness.Root;
        harness.ConfigureHandler((number, body, _) =>
        {
            if (number == 1)
            {
                return Task.FromResult(CreateToolBatchSseResponse((
                    "spawn",
                    "manage_subagent",
                    """{"action":"spawn","title":"Review","prompt":"Check imports"}""")));
            }
            if (number == 2) return Task.FromResult(CreateTextSseResponse("Original report"));
            if (number == 4)
            {
                var agentId = root.Data.Subagents.Keys.Single();
                var args = JsonSerializer.Serialize(new { action = "continue", agentId, prompt = "Check exports", runInBackground = true });
                return Task.FromResult(CreateToolBatchSseResponse(("continue", "manage_subagent", args)));
            }

            var input = body.GetProperty("input").ToString();
            if (input.Contains("Parent request", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateTextSseResponse("Acknowledged"));
            }

            return Task.FromResult(input.Contains("approved as", StringComparison.Ordinal)
                ? CreateTextSseResponse("Exports checked")
                : CreateToolBatchSseResponse(("child", "consent_probe", "{}")));
        });

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Parent request", []), harness.Assistant);
        await WaitUntilAsync(() => !root.IsBusy && harness.Requests.Count == 3, TimeSpan.FromSeconds(5));
        var agent = root.GetSubagent(root.Data.Subagents.Keys.Single());
        var first = root.Data.SelectedNodes[^1];
        harness.Settings.Plugin.ApprovalMode = ToolApprovalMode.Ask;
        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Continue review", []), harness.Assistant);
        var consent = await WaitForConsentItemAsync(root, TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => !root.HasForegroundOperation && root.BackgroundJobs.HasActiveJobs, TimeSpan.FromSeconds(5));
        var job = root.BackgroundJobs.ActiveJobs.Single();
        var childRequest = harness.Requests.Skip(4).Single(request =>
            !request.GetProperty("input").ToString().Contains("Parent request", StringComparison.Ordinal));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(childRequest.GetProperty("input").ToString(), Does.Contain("Original report").And.Contain("Check exports"));
            Assert.That(childRequest.GetRawText(), Does.Not.Contain("manage_subagent"));
            Assert.That(agent.CurrentApprovalState, Is.SameAs(root.CurrentApprovalState));
            Assert.That(agent.CurrentApprovalState?.Mode, Is.EqualTo(ToolApprovalMode.Ask));
            Assert.That(job.ReadLiveOutput(), Does.Not.Contain("Original report"));
            Assert.That(await root.SelectChildAsync(first, null), Is.False);
        }

        harness.Settings.Plugin.ApprovalMode = ToolApprovalMode.FullAccess;
        consent.Command.Execute(ConsentDecision.AllowOnce);
        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Requests.Any(request => request.GetProperty("input").ToString().Contains("approved as Ask")), Is.True);
            Assert.That(job.Output, Does.Contain("Exports checked").And.Not.Contain("Original report"));

            // The two calls link to the same agent, but the background receipt must not turn
            // into a second copy of the final notification, or overwrite the original answer.
            var markers = GetSubagentActivities(root);
            Assert.That(markers, Has.Length.EqualTo(2));
            Assert.That(markers.Select(marker => marker.Agent), Is.All.SameAs(agent.Data.Metadata));
            Assert.That(markers[0].Details.Select(item => item.TextKey.ToString()), Is.EqualTo(["Check imports", "Original report"]));
            Assert.That(markers[1].Details.Select(item => item.TextKey.ToString()), Is.EqualTo(new[]
            {
                "Check exports",
                LocaleKey.ChatSubagentActivity_Background.I18N()
            }));
            Assert.That(root.Data.SelectedNodes.Count(node => node.Message is BackgroundJobNotificationChatMessage), Is.EqualTo(1));
            Assert.That(agent.CurrentApprovalState, Is.Null);
        }
    }

    [AvaloniaTest]
    public async Task ManageSubagent_WhenContinuingAcrossVisualTurns_ExpiresOnlyTheOldestTarget()
    {
        var backend = new AutomationHostSessionTests.TestBackend(shouldUsePointIdentity: true);
        await using var harness = new TestChatHarness(shouldIncludeEssentialPlugin: true, visualBackend: backend);
        var root = harness.Root;
        harness.ConfigureHandler((number, _, _) =>
        {
            // Each blocking delegation makes one parent call, one child call and one parent reply.
            if (number % 3 != 1) return Task.FromResult(CreateTextSseResponse("Done"));

            var args = number == 1
                ? """{"action":"spawn","title":"Inspect","prompt":"Check the window"}"""
                : JsonSerializer.Serialize(new { action = "continue", agentId = root.Data.Subagents.Keys.Single(), prompt = "Check again" });
            return Task.FromResult(CreateToolBatchSseResponse(($"inspect-{number}", "manage_subagent", args)));
        });

        var visual = harness.VisualService;
        var query = new VisualQueryRequest { Directions = VisualContextTraverseDirections.Origin };
        for (var turn = 1; turn <= VisualContext.DefaultMaximumRetainedTurnCount + 2; turn++)
        {
            await harness.ChatService.SendMessageAsync(root, new UserChatMessage($"Inspect {turn}", []), harness.Assistant);
            await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));
            var child = root.GetSubagent(root.Data.Subagents.Keys.Single());
            Assert.That(child.Data.SelectedTurns, Has.Count.EqualTo(turn));
            if (turn == 1)
            {
                Assert.That(child.VisualState.HasLiveContext, Is.False);
            }

            using var source = await visual.AcquireAnchorAsync(VisualElementLocator.FromPoint(new PixelPoint(turn, 0)))
                ?? throw new AssertionException("Missing test anchor.");
            using var anchor = await visual.MoveAnchorAsync(child.VisualState, source);
            var result = await visual.BuildAnchorsAsync(child.VisualState, [anchor], query);
            Assert.That(result.Value.Content, Does.Contain($"id={turn}"));
        }

        var state = root.GetSubagent(root.Data.Subagents.Keys.Single()).VisualState;
        Assert.That((await visual.ReadTextAsync(state, 2)).Value, Does.Contain("hello world"));
        var expired = await Assert.ThrowsAsync<RpcRemoteException>(async () => await visual.ReadTextAsync(state, 1));
        Assert.That(expired?.RemoteMessage, Does.Contain("Visual target 1 is no longer available"));
    }

    [AvaloniaTest]
    public async Task ManageSubagent_WhenParentForksAfterReload_OnlyUsesChildHistoryOnTheChosenPath()
    {
        await using var harness = new TestChatHarness(shouldIncludeEssentialPlugin: true);
        var root = harness.Root;
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number switch
        {
            1 => CreateToolBatchSseResponse(("spawn", "manage_subagent", """{"action":"spawn","title":"Review","prompt":"Start review"}""")),
            2 => CreateTextSseResponse("Shared finding"),
            4 => FollowUp("Left task"),
            5 => CreateTextSseResponse("Only on the left"),
            7 => FollowUp("Right task"),
            8 => CreateTextSseResponse("Only on the right"),
            _ => CreateTextSseResponse("Acknowledged")
        }));

        await SendAsync(harness, root, "Start");
        var first = root.Data.SelectedNodes[^1];
        await SendAsync(harness, root, "Explore left");
        await harness.ContextManager.FlushPendingSavesAsync();

        await using var cold = await new ChatTurnStorage(harness.DbFactory).LoadContextAsync(root.Data.Metadata.Id);
        var fork = cold.Data.FindNode(first.Id) ?? throw new AssertionException("Missing parent fork.");
        Assert.That(await cold.SelectChildAsync(fork, null), Is.True);
        await SendAsync(harness, cold, "Explore right");
        var child = cold.Data.Subagents.Values.Single();
        var input = harness.Requests[7].GetProperty("input").ToString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(input, Does.Contain("Shared finding").And.Contain("Right task").And.Not.Contain("Only on the left"));
            Assert.That(child.SelectedTurns, Has.Count.EqualTo(2));
            Assert.That(child.SelectedTurns[0].SelectedNodes[^1].Children, Has.Count.EqualTo(2));
            Assert.That(child.SelectedNodes[^1].Message.ToString(), Does.Contain("Only on the right"));
        }

        HttpResponseMessage FollowUp(string prompt)
        {
            var args = JsonSerializer.Serialize(new { action = "continue", agentId = root.Data.Subagents.Keys.Single(), prompt });
            return CreateToolBatchSseResponse((prompt, "manage_subagent", args));
        }

        static async Task SendAsync(TestChatHarness harness, RootChatContext chat, string message)
        {
            Assert.That(await harness.ChatService.SendMessageAsync(chat, new UserChatMessage(message, []), harness.Assistant), Is.True);
            await WaitUntilAsync(() => !chat.IsBusy && chat.CanChangeBranch, TimeSpan.FromSeconds(5));
        }
    }

    [AvaloniaTest]
    public async Task ManageSubagent_WhenOrdinaryToolsAreBlocked_StopOnlyCancelsTheTargetAndHardStopDrainsTheRest()
    {
        var blocker = new SteerTestPlugin(onConsentTool: async (_, execution, token) =>
        {
            execution.TryMoveToBackground();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return "unreachable";
        });
        await using var harness = new TestChatHarness(blocker, shouldIncludeEssentialPlugin: true);
        var root = harness.Root;
        var parentRequests = 0;
        harness.ConfigureHandler(async (_, body, token) =>
        {
            if (!body.GetProperty("input").ToString().Contains("Parent request", StringComparison.Ordinal))
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            switch (++parentRequests)
            {
                case 1:
                    return CreateToolBatchSseResponse(
                        ("first", "manage_subagent", """{"action":"spawn","title":"First","prompt":"Task A","runInBackground":true}"""),
                        ("second", "manage_subagent", """{"action":"spawn","title":"Second","prompt":"Task B","runInBackground":true}"""));
                case 2:
                    return CreateToolBatchSseResponse(("block", "consent_probe", "{}"));
                case 3:
                {
                    var agentId = root.Data.Subagents.Values.Single(data => data.Metadata.Topic == "First").Metadata.Id;
                    return CreateToolBatchSseResponse(("stop", "manage_subagent", JsonSerializer.Serialize(new { action = "stop", agentId })));
                }
                default:
                    return CreateTextSseResponse("Acknowledged");
            }
        });

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Parent request", []), harness.Assistant);
        await WaitUntilAsync(
            () => !root.HasForegroundOperation && root.BackgroundJobs.ListJobs().Any(job => job.Label == "First" && job.IsCompleted),
            TimeSpan.FromSeconds(5));
        var jobs = root.BackgroundJobs.ListJobs();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(jobs, Has.Count.EqualTo(3));
            Assert.That(jobs.Single(job => job.Label == "First").Status, Is.EqualTo("canceled"));
            Assert.That(jobs.Single(job => job.Label == "Second").Status, Is.EqualTo("running"));
            Assert.That(jobs.Single(job => job.ToolName == "consent_probe").Status, Is.EqualTo("running"));
            var stop = GetSubagentActivities(root).Last();
            Assert.That(stop.Agent?.Topic, Is.EqualTo("First"));
            Assert.That(stop.Details.Single().TextKey.ToString(), Is.EqualTo(LocaleKey.ChatSubagentActivity_StopRequested.I18N()));
        }

        root.Cancel();
        await WaitUntilAsync(() => root.CanChangeBranch && !root.IsBusy, TimeSpan.FromSeconds(5));
        Assert.That(jobs.All(job => job.Status == "canceled"), Is.True);
    }

    private static ChatSubagentActivity[] GetSubagentActivities(RootChatContext root)
    {
        return root.Data.SelectedNodes.Select(node => node.Message)
            .OfType<AssistantChatMessage>()
            .SelectMany(message => message.Items.OfType<AssistantChatMessageFunctionCallSpan>())
            .SelectMany(span => span.Items)
            .Select(message => message.Capture().Subagent)
            .OfType<ChatSubagentActivity>()
            .ToArray();
    }
}
