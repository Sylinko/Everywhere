using System.Reactive.Disposables;
using Avalonia.Headless.NUnit;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Chat.Permissions;
using Everywhere.Core.Tests.Chat;
using Everywhere.Harness;
using Everywhere.Statistics;
using Everywhere.StrategyEngine;
using Everywhere.ViewModels;
using NSubstitute;

namespace Everywhere.Core.Tests.Harness;

public sealed partial class QueueAndSteerTests
{
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Approval_WhenDefaultChangesBeforeGeneration_OnlySwitchNowBypassesTheFirstConsent(bool shouldSwitchNow)
    {
        var invokedMode = default(ToolApprovalMode?);
        var plugin = new SteerTestPlugin(onConsentTool: (_, execution, _) =>
        {
            invokedMode = execution.ApprovalMode;
            return Task.FromResult("done");
        });
        using var harness = new TestChatHarness(plugin, ToolApprovalMode.Ask);
        using var lifetime = new CompositeDisposable();
        var composer = CreateApprovalComposer(harness, lifetime);
        var root = harness.Root;

        // The user message is already in the tree, but no generation exists during input processing.
        var recording = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Statistics.RecordTurnAsync(
                Arg.Any<ChatData>(),
                Arg.Any<ChatMessageNode?>(),
                StatisticsTurnKind.Send,
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                recording.TrySetResult();
                return release.Task;
            });
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("first", "consent_probe", "{}"))
            : CreateTextSseResponse("Done.")));

        try
        {
            await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Start", []), harness.Assistant);
            await recording.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(root.GenerationContext, Is.Null);
            Assert.That(root.CurrentApprovalState?.Mode, Is.EqualTo(ToolApprovalMode.Ask));

            harness.Settings.Plugin.ApprovalMode = ToolApprovalMode.FullAccess;
            await WaitUntilAsync(() => composer.IsApprovalModeChangePending, TimeSpan.FromSeconds(5));
            Assert.That(composer.EffectiveApprovalOption.Mode, Is.EqualTo(ToolApprovalMode.Ask));
            if (shouldSwitchNow)
            {
                Assert.That(composer.SwitchApprovalModeNowCommand.CanExecute(null), Is.True);
                composer.SwitchApprovalModeNowCommand.Execute(null);
            }
        }
        finally
        {
            release.TrySetResult(null);
        }

        if (!shouldSwitchNow)
        {
            var consent = await WaitForConsentItemAsync(root, TimeSpan.FromSeconds(5));
            Assert.That(invokedMode, Is.Null);
            consent.Command.Execute(ConsentDecision.AllowOnce);
        }

        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(5));
        Assert.That(invokedMode, Is.EqualTo(shouldSwitchNow ? ToolApprovalMode.FullAccess : ToolApprovalMode.Ask));
    }

    [AvaloniaTest]
    public async Task Approval_WhenResumingAnArchivedSteer_RequiresConsentUnderTheNewDefault()
    {
        var invokedMode = default(ToolApprovalMode?);
        var plugin = new SteerTestPlugin(onConsentTool: (_, execution, _) =>
        {
            invokedMode = execution.ApprovalMode;
            return Task.FromResult("Done.");
        });
        await using var harness = new TestChatHarness(plugin);
        var root = harness.Root;
        var metadata = root.Data.Metadata;
        harness.ConfigureHandler(async (number, _, token) =>
        {
            if (number == 1)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return number == 2
                ? CreateToolBatchSseResponse(("resumed", "consent_probe", "{}"))
                : CreateTextSseResponse("Done.");
        });

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Start", []), harness.Assistant);
        await WaitUntilAsync(() => harness.Requests.Count == 1, TimeSpan.FromSeconds(5));
        var steer = new UserChatMessage("Change of plan", []);
        await harness.ChatService.SubmitMessageAsync(root, steer, harness.Assistant, ChatInputDeliveryMode.Steer);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.PendingInputs.HasReadySteers, Is.True);
            Assert.That(root.CurrentApprovalState?.Mode, Is.EqualTo(ToolApprovalMode.FullAccess));
        }

        await harness.ContextManager.ArchiveAsync(metadata).WaitAsync(TimeSpan.FromSeconds(10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.PendingInputs.IsDrainPaused, Is.True);
            Assert.That(root.CurrentApprovalState, Is.Null);
        }

        // A live root survives archive and restore, so reloading from storage cannot reset the mode for us.
        harness.Settings.Plugin.ApprovalMode = ToolApprovalMode.Ask;
        await harness.ContextManager.RestoreAsync(metadata);
        harness.ContextManager.CurrentMetadata = metadata;
        await WaitUntilAsync(() => harness.Root == root, TimeSpan.FromSeconds(5));
        harness.ChatService.Resume(root);

        var consent = await WaitForConsentItemAsync(root, TimeSpan.FromSeconds(5));
        Assert.That(invokedMode, Is.Null);
        consent.Command.Execute(ConsentDecision.AllowOnce);
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(5));

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(invokedMode, Is.EqualTo(ToolApprovalMode.Ask));
        Assert.That(harness.Requests[1].GetProperty("input").ToString(), Does.Contain(steer.Content));
    }

    [AvaloniaTest]
    public async Task Approval_WhenDefaultChangesAsPausedSteerIsPublished_StillReviewsTheCall()
    {
        await using var harness = new TestChatHarness(new SteerTestPlugin(), ToolApprovalMode.Auto);
        harness.Settings.SystemAssistant.ToolApproval = new AutoHybridAssistant();
        var pluginSettings = harness.Settings.Plugin;
        var root = harness.Root;
        root.Data.StartTurn(new UserChatMessage("Start", []));
        root.Data.Append(new AssistantChatMessage { IsCanceled = true });
        var steer = new UserChatMessage("Change of plan", []);
        root.PendingInputs.Enqueue(steer, ChatInputDeliveryMode.Steer, harness.Assistant);
        root.Cancel();

        // Change only the saved default at the first observable point after admission.
        root.Data.BranchChanged += (_, _) =>
        {
            if (root.Data.SelectedNodes[^1].Message == steer)
            {
                pluginSettings.ApprovalMode = ToolApprovalMode.FullAccess;
            }
        };

        var reviews = 0;
        harness.ConfigureHandler((number, request, _) =>
        {
            if (number == 1)
            {
                return Task.FromResult(CreateToolBatchSseResponse(("call", "consent_probe", "{}")));
            }

            if (!request.GetProperty("input").ToString().Contains("EFFECTIVE_HISTORY", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateTextSseResponse("Done."));
            }

            reviews++;
            return Task.FromResult(CreateApprovalDecisionSseResponse("allow"));
        });

        Assert.That(harness.ChatService.ResumePendingInputs(root), Is.True);
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(5));

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(pluginSettings.ApprovalMode, Is.EqualTo(ToolApprovalMode.FullAccess));
        Assert.That(reviews, Is.EqualTo(1));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Approval_WhenDefaultChangesDuringBackgroundWork_SteerAndWakeKeepTheTurnMode(bool shouldQueueNextTurn)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var modes = new List<ToolApprovalMode>();
        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, ct) =>
        {
            modes.Add(execution.ApprovalMode);
            if (modes.Count == 1)
            {
                execution.TryMoveToBackground(BackgroundMode.Independent);
                await release.Task.WaitAsync(ct);
            }

            return "done";
        });

        using var harness = new TestChatHarness(plugin, ToolApprovalMode.Auto);
        harness.Settings.SystemAssistant.ToolApproval = new AutoHybridAssistant();
        var root = harness.Root;
        var reviews = 0;
        var responses = 0;
        harness.ConfigureHandler((_, request, _) =>
        {
            if (request.GetProperty("input").ToString().Contains("EFFECTIVE_HISTORY", StringComparison.Ordinal))
            {
                reviews++;
                return Task.FromResult(CreateApprovalDecisionSseResponse("allow"));
            }

            // Each of the original request, Steer, wake and next turn calls one tool.
            responses++;
            return Task.FromResult(responses % 2 == 1
                ? CreateToolBatchSseResponse(($"call-{responses}", "consent_probe", "{}"))
                : CreateTextSseResponse("Noted."));
        });

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Start", []), harness.Assistant);
        try
        {
            await WaitUntilAsync(() => !root.HasForegroundOperation && root.BackgroundJobs.HasActiveJobs, TimeSpan.FromSeconds(10));
            if (shouldQueueNextTurn)
            {
                // A queued message samples the default on admission, not when it enters the tray.
                await harness.ChatService.SubmitMessageAsync(
                    root,
                    new UserChatMessage("Next turn", []),
                    harness.Assistant,
                    ChatInputDeliveryMode.Queue);
            }

            harness.Settings.Plugin.ApprovalMode = ToolApprovalMode.FullAccess;
            Assert.That(root.GenerationContext, Is.Null);
            Assert.That(root.CurrentApprovalState?.Mode, Is.EqualTo(ToolApprovalMode.Auto));
            await harness.ChatService.SubmitMessageAsync(root, new UserChatMessage("Status?", []), harness.Assistant, ChatInputDeliveryMode.Steer);
            await WaitUntilAsync(() => !root.HasForegroundOperation && responses == 4, TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.TrySetResult();
        }

        if (!shouldQueueNextTurn)
        {
            await WaitUntilAsync(() => !root.IsBusy && responses == 6, TimeSpan.FromSeconds(10));
            await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Next turn", []), harness.Assistant);
        }

        await WaitUntilAsync(() => !root.IsBusy && responses == 8, TimeSpan.FromSeconds(10));
        await root.DispatchAsync(() => Assert.That(root.CurrentApprovalState, Is.Null));

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(modes, Is.EqualTo(new[] { ToolApprovalMode.Auto, ToolApprovalMode.Auto, ToolApprovalMode.Auto, ToolApprovalMode.FullAccess }));
        Assert.That(reviews, Is.EqualTo(3));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Approval_WhenSwitchingNow_UpdatesQueuedButNotRunningInvocations(bool shouldSteer)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSteer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                execution.TryMoveToBackground();
                await release.Task.WaitAsync(ct);
            }

            return execution.ApprovalMode.ToString();
        });

        using var harness = new TestChatHarness(plugin, ToolApprovalMode.FullAccess);
        using var lifetime = new CompositeDisposable();
        var manager = harness.ContextManager;
        var composer = CreateApprovalComposer(harness, lifetime);
        harness.Settings.SystemAssistant.ToolApproval = new AutoHybridAssistant();
        var root = harness.Root;
        var reviews = 0;
        harness.ConfigureHandler(async (number, request, ct) =>
        {
            if (number == 1)
            {
                return CreateToolBatchSseResponse(
                    ("first", "consent_probe", """{"title":"First"}"""),
                    ("queued", "consent_probe", """{"title":"Queued"}"""));
            }

            if (shouldSteer && number == 3) await finishSteer.Task.WaitAsync(ct);
            if (!request.GetProperty("input").ToString().Contains("EFFECTIVE_HISTORY", StringComparison.Ordinal))
            {
                return CreateTextSseResponse("Noted.");
            }

            reviews++;
            return CreateApprovalDecisionSseResponse("allow");
        });

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Run both", []), harness.Assistant);
        try
        {
            await WaitUntilAsync(() => !root.HasForegroundOperation && root.BackgroundJobs.ActiveJobs.Count == 2, TimeSpan.FromSeconds(10));
            harness.Settings.Plugin.ApprovalMode = ToolApprovalMode.Auto;
            await WaitUntilAsync(() => composer.IsApprovalModeChangePending, TimeSpan.FromSeconds(5));
            Assert.That(composer.EffectiveApprovalOption.Mode, Is.EqualTo(ToolApprovalMode.FullAccess));

            manager.CreateNewCommand.Execute(null);
            await WaitUntilAsync(() => !composer.IsApprovalModeChangePending, TimeSpan.FromSeconds(5));
            Assert.That(composer.EffectiveApprovalOption.Mode, Is.EqualTo(ToolApprovalMode.Auto));
            manager.CurrentMetadata = root.Data.Metadata;
            await WaitUntilAsync(() => manager.Current == root && composer.IsApprovalModeChangePending, TimeSpan.FromSeconds(5));

            var state = root.CurrentApprovalState ?? throw new AssertionException("Expected an active turn.");
            if (shouldSteer)
            {
                await harness.ChatService.SubmitMessageAsync(
                    root,
                    new UserChatMessage("Status?", []),
                    harness.Assistant,
                    ChatInputDeliveryMode.Steer);
                await WaitUntilAsync(() => harness.Requests.Count == 3, TimeSpan.FromSeconds(10));
                Assert.That(root.GenerationContext?.ApprovalState, Is.SameAs(state));
            }

            Assert.That(composer.SwitchApprovalModeNowCommand.CanExecute(null), Is.True);
            composer.SwitchApprovalModeNowCommand.Execute(null);
            Assert.That(state.Mode, Is.EqualTo(ToolApprovalMode.Auto));
            Assert.That(composer.IsApprovalModeChangePending, Is.False);
        }
        finally
        {
            release.TrySetResult();
            finishSteer.TrySetResult();
        }

        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(10));
        var jobs = root.BackgroundJobs.ListJobs();
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(jobs.Single(job => job.Label == "First").Output, Is.EqualTo(nameof(ToolApprovalMode.FullAccess)));
        Assert.That(jobs.Single(job => job.Label == "Queued").Output, Is.EqualTo(nameof(ToolApprovalMode.Auto)));
        Assert.That(reviews, Is.EqualTo(1));
    }

    private static ChatWindowViewModel CreateApprovalComposer(TestChatHarness harness, CompositeDisposable lifetime)
    {
        return ChatContextManagerIncrementalLoadingTests.CreateComposer(
            harness.ContextManager,
            harness.ChatService,
            lifetime,
            Substitute.For<IStrategyEngine>(),
            settings: harness.Settings);
    }
}
