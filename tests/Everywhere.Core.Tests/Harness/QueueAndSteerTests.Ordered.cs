using System.Text.Json;
using Avalonia.Headless.NUnit;
using Everywhere.Chat;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;

namespace Everywhere.Core.Tests.Harness;

public sealed partial class QueueAndSteerTests
{
    [AvaloniaTest]
    public async Task OrderedTools_WhenControlCancelsTheMiddleBatch_LaterCallsStillWaitForTheFirstBatch()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var canceledCalls = 0;
        var plugin = new SteerTestPlugin(
            onBackgroundTool: _ => Task.FromResult($"Read {Interlocked.Increment(ref reads)}"),
            onSerialTool: () =>
            {
                Interlocked.Increment(ref canceledCalls);
                return "Unexpected invocation";
            },
            onConsentTool: async (_, execution, ct) =>
            {
                execution.TryMoveToBackground();
                await release.Task.WaitAsync(ct);
                return "First finished";
            });

        using var harness = new TestChatHarness(plugin, shouldIncludeEssentialPlugin: true);
        var root = harness.Root;
        harness.ConfigureHandler((number, _, _) =>
        {
            if (number == 1)
            {
                return Task.FromResult(CreateToolBatchSseResponse(
                    ("first", "consent_probe", """{"title":"First"}"""),
                    ("second", "bg_probe", """{"title":"Same batch"}""")));
            }

            if (number == 2)
            {
                return Task.FromResult(CreateToolBatchSseResponse(("middle", "serial_probe", "{}")));
            }

            if (number == 3)
            {
                // Both controls follow an ordinary call in the same request. Neither may wait for it.
                var target = root.BackgroundJobs.ListJobs().Single(job => job.ToolName == "serial_probe");
                var stop = JsonSerializer.Serialize(new { action = "stop", jobId = target.JobId });
                return Task.FromResult(CreateToolBatchSseResponse(
                    ("last", "bg_probe", """{"title":"Last batch"}"""),
                    ("list", "manage_background_jobs", """{"action":"list"}"""),
                    ("stop", "manage_background_jobs", stop)));
            }

            return Task.FromResult(CreateTextSseResponse("Noted."));
        });

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Run in order", []), harness.Assistant);
        try
        {
            await WaitUntilAsync(() => harness.Requests.Count >= 4 && !root.HasForegroundOperation, TimeSpan.FromSeconds(10));
            var results = harness.Requests[3].GetProperty("input").EnumerateArray()
                .Where(step => step.GetProperty("type").GetString() == "function_result")
                .ToDictionary(step => step.GetProperty("call_id").GetString() ?? string.Empty, GetToolResultText);
            var jobs = root.BackgroundJobs.ListJobs();
            var first = jobs.Single(job => job.Label == "First");
            var second = jobs.Single(job => job.Label == "Same batch");
            var middle = jobs.Single(job => job.ToolName == "serial_probe");
            var last = jobs.Single(job => job.Label == "Last batch");
            using var assertions = Assert.EnterMultipleScope();
            Assert.That(results["second"], Does.Contain("queued").IgnoreCase.And.Contain(second.JobId));
            Assert.That(results["middle"], Does.Contain("queued").IgnoreCase.And.Contain(middle.JobId));
            Assert.That(results["last"], Does.Contain("queued").IgnoreCase.And.Contain(last.JobId));
            Assert.That(results["list"], Does.Contain("queued").IgnoreCase.And.Contain(first.JobId));
            Assert.That(results["stop"], Does.Contain(middle.JobId));
            Assert.That(reads, Is.Zero);
            Assert.That(canceledCalls, Is.Zero);
        }
        finally
        {
            release.TrySetResult();
        }

        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(10));
        var wakes = root.Data.SelectedNodes.Select(node => node.Message).OfType<BackgroundJobNotificationChatMessage>().ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(wakes, Has.Length.EqualTo(4));
            Assert.That(wakes.Single(wake => wake.Label == "First").Output, Is.EqualTo("First finished"));
            Assert.That(wakes.Single(wake => wake.Label == "Same batch").Output, Is.EqualTo("Read 1"));
            Assert.That(wakes.Single(wake => wake.ToolName == "serial_probe").IsSuccess, Is.False);
            Assert.That(wakes.Single(wake => wake.Label == "Last batch").Output, Is.EqualTo("Read 2"));
            Assert.That(canceledCalls, Is.Zero);
        }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task QueuedTool_WhenOnlyTheDefaultChanges_SteerAndQueuedCallStillRequireApproval(bool shouldApprove)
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
        using var harness = new TestChatHarness(plugin, ToolApprovalMode.Ask);
        var root = harness.Root;
        harness.ConfigureHandler(async (number, _, ct) =>
        {
            if (number == 1)
            {
                return CreateToolBatchSseResponse(
                    ("first", "consent_probe", """{"title":"First"}"""),
                    ("queued", "consent_probe", """{"title":"Queued"}"""));
            }

            // Hold the next generation open so the queued invocation has a different foreground owner.
            if (number == 3) await finishSteer.Task.WaitAsync(ct);
            return CreateTextSseResponse("Noted.");
        });

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Ask before each operation", []), harness.Assistant);
        try
        {
            var firstConsent = await WaitForConsentItemAsync(root, TimeSpan.FromSeconds(5));
            var origin = root.GenerationContext;
            firstConsent.Command.Execute(ConsentDecision.AllowOnce);
            await WaitUntilAsync(() => !root.HasForegroundOperation, TimeSpan.FromSeconds(5));
            Assert.That(origin?.IsDisposed, Is.True);
            Assert.That(root.UserInterfaceBroker.ChatPluginUserInterfaceItems.OfType<ChatPluginUserInterfaceConsentRequestItem>(), Is.Empty);

            harness.Settings.Plugin.ApprovalMode = ToolApprovalMode.FullAccess;
            await harness.ChatService.SubmitMessageAsync(
                root,
                new UserChatMessage("How is it going?", []),
                harness.Assistant,
                ChatInputDeliveryMode.Steer);
            await WaitUntilAsync(() => harness.Requests.Count == 3, TimeSpan.FromSeconds(5));
            Assert.That(root.GenerationContext, Is.Not.SameAs(origin));
            Assert.That(root.GenerationContext?.ApprovalState, Is.SameAs(origin?.ApprovalState));
            Assert.That(root.GenerationContext?.ApprovalMode, Is.EqualTo(ToolApprovalMode.Ask));

            release.TrySetResult();
            var queuedConsent = await WaitForConsentItemAsync(root, TimeSpan.FromSeconds(5));
            Assert.That(calls, Is.EqualTo(1));
            queuedConsent.Command.Execute(shouldApprove ? ConsentDecision.AllowOnce : ConsentDecision.Deny());
        }
        finally
        {
            release.TrySetResult();
            finishSteer.TrySetResult();
        }

        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(10));
        var result = root.Data.SelectedNodes.Select(node => node.Message)
            .OfType<BackgroundJobNotificationChatMessage>()
            .Single(wake => wake.Label == "Queued");
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(result.IsSuccess, Is.EqualTo(shouldApprove));
        Assert.That(calls, Is.EqualTo(shouldApprove ? 2 : 1));
        if (shouldApprove) Assert.That(result.Output, Is.EqualTo(nameof(ToolApprovalMode.Ask)));
    }

    [AvaloniaTest]
    public async Task OrderedTools_WhenConversationStops_DoesNotStartTheQueuedCallOrWakeTheModel()
    {
        var queuedCalls = 0;
        var plugin = new SteerTestPlugin(
            onSerialTool: () =>
            {
                Interlocked.Increment(ref queuedCalls);
                return "Not expected";
            },
            onConsentTool: async (_, execution, ct) =>
            {
                execution.TryMoveToBackground();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return "Not expected";
            });
        using var harness = new TestChatHarness(plugin);
        var root = harness.Root;
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("active", "consent_probe", "{}"), ("waiting", "serial_probe", "{}"))
            : CreateTextSseResponse("Waiting.")));

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Start both", []), harness.Assistant);
        try
        {
            await WaitUntilAsync(() => root.BackgroundJobs.ActiveJobs.Count == 2 && !root.HasForegroundOperation, TimeSpan.FromSeconds(5));
            Assert.That(root.BackgroundJobs.ActiveJobs.Last().IsQueued, Is.True);
            Assert.That(root.CanChangeBranch, Is.False);
        }
        finally
        {
            root.Cancel();
        }

        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));
        await root.DispatchAsync(() => Assert.That(root.CurrentApprovalState, Is.Null));
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(queuedCalls, Is.Zero);
        Assert.That(harness.Requests, Has.Count.EqualTo(2));
        Assert.That(root.BackgroundJobs.ListJobs().All(job => job.IsCompleted && job.IsAutoWakeSuppressed), Is.True);
    }
}