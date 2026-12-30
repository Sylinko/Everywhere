using System.Text.Json;
using Avalonia.Headless.NUnit;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.Prompting;
using NSubstitute;
using Tabler.Avalonia;

namespace Everywhere.Core.Tests.Harness;

public sealed partial class QueueAndSteerTests
{
    [AvaloniaTest]
    public async Task BackgroundJobs_WhenFailuresWakeTogether_FitTheEscapedErrorsInTheSharedBudget()
    {
        await using var harness = new TestChatHarness();
        var error = "Start </background-job>" + string.Concat(Enumerable.Repeat(" error", 1010)) + " end";
        var failed = Enumerable.Range(0, 5)
            .Select(i => new ChatBackgroundJobNotification($"job-{i}", "lookup", "Lookup", false, null, error, DateTimeOffset.UtcNow))
            .ToArray();
        var wakes = BackgroundJobNotificationChatMessage.CreateBatch(failed, 8192, harness.Root);
        var bodies = wakes.Select(wake => BackgroundJobNotificationChatMessage.EscapeBody(wake.Body)).ToArray();

        Assert.That(bodies, Has.Length.EqualTo(5));
        foreach (var body in bodies)
        {
            Assert.That(body, Does.StartWith("Start &lt;/background-job>").And.EndWith(" end"));
        }

        Assert.That(bodies.Sum(TokenHelper.EstimateTokenCount), Is.LessThanOrEqualTo(4096));
    }

    [AvaloniaTest]
    public async Task Terminal_WhenInlineLogsShareAWake_RetainsTheEndOfEachRun()
    {
        await using var harness = new TestChatHarness();
        var padding = string.Concat(Enumerable.Repeat(" log", 3000));
        var log = $"START{padding} FINAL_FAILURE{padding} Exit code: 1";
        var jobs = new[] { "a", "b" }.Select(id =>
            new ChatBackgroundJobNotification(id, "execute_in_terminal", "Run", true, log, null, DateTimeOffset.UtcNow)).ToArray();
        var wakes = BackgroundJobNotificationChatMessage.CreateBatch(jobs, 0, harness.Root);

        foreach (var wake in wakes)
        {
            Assert.That(wake.Output, Does.Contain("FINAL_FAILURE").And.EndWith("Exit code: 1").And.Not.Contain("START"));
            Assert.That(TokenHelper.EstimateTokenCount(wake.Output), Is.LessThanOrEqualTo(4000));
        }
    }

    [AvaloniaTest]
    public async Task ManageBackgroundJobs_WhenReadingLongLiveOutput_SpillsAndKeepsABoundedModelPreview()
    {
        using var harness = new TestChatHarness(shouldIncludeEssentialPlugin: true);
        var root = harness.Root;
        var text = $"First line{string.Concat(Enumerable.Repeat(" sample", 24000))} last line";
        var message = new FunctionCallChatMessage(TablerIconKind.Robot, new DirectLocaleKey("Agent"));
        message.DisplaySink.AppendBlock(new ChatPluginTextDisplayBlock(text));
        var release = new TaskCompletionSource<(ToolResultRecord, Exception?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = await root.BackgroundJobs.RegisterDetachedJobAsync(
            root,
            null,
            "manage_subagent",
            "Read the docs",
            message,
            release.Task,
            new CancellationTokenSource(),
            Substitute.For<IChatBackgroundJobCompletionHandler>());
        try
        {
            var arguments = JsonSerializer.Serialize(new { action = "output", jobId = job.JobId });
            harness.ConfigureHandler((n, _, _) => Task.FromResult(n == 1
                ? CreateToolBatchSseResponse(("progress", "manage_background_jobs", arguments))
                : CreateTextSseResponse("Noted.")));
            await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Check progress", []), harness.Assistant);
            await WaitUntilAsync(() => harness.Requests.Count == 2 && !root.HasForegroundOperation, TimeSpan.FromSeconds(10));

            var reply = harness.Requests[1].GetProperty("input").EnumerateArray().Last().GetProperty("result").ToString();
            var directory = Path.Combine(root.WorkingDirectory, ToolOutputWriter.OutputDirectoryName);
            var file = Directory.GetFiles(directory, "*.txt").Single();
            using var assertions = Assert.EnterMultipleScope();
            Assert.That(reply, Does.Contain("Output spilled to file:").And.Contain("First line").And.Contain("last line"));
            Assert.That(TokenHelper.EstimateTokenCount(reply), Is.LessThan(9000));
            Assert.That(await File.ReadAllTextAsync(file), Does.Contain(job.JobId).And.Contain(text));
        }
        finally
        {
            release.TrySetResult((new ToolResultRecord(job.ToolName, null, null, "Done"), null));
            await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(5));
        }
    }

    [AvaloniaTest]
    public async Task BackgroundJob_WhenStoppedWithLongPartialOutput_PreservesTheFileAndBoundsTheWake()
    {
        var partial = $"Beginning{string.Concat(Enumerable.Repeat(" sample", 24000))} final progress";
        var plugin = new SteerTestPlugin(onConsentTool: async (ui, execution, ct) =>
        {
            await ui.DisplaySink.AppendBlockAsync(new ChatPluginTextDisplayBlock("Waiting for the last step"));
            execution.TryMoveToBackground();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return "unreachable";
            }
            catch (OperationCanceledException)
            {
                execution.SetPartialOutput(ToolContentResult.PartialText(partial));
                throw;
            }
        });
        using var harness = new TestChatHarness(plugin);
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("job", "consent_probe", "{}"))
            : CreateTextSseResponse("Noted.")));

        var root = harness.Root;
        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Start a job", []), harness.Assistant);
        await WaitUntilAsync(() => root.BackgroundJobs.HasActiveJobs && !root.HasForegroundOperation, TimeSpan.FromSeconds(5));
        var job = root.BackgroundJobs.ActiveJobs.Single();
        job.RequestStop();
        await WaitUntilAsync(() => !root.IsBusy && harness.Requests.Count == 3, TimeSpan.FromSeconds(10));

        var directory = Path.Combine(root.WorkingDirectory, ToolOutputWriter.OutputDirectoryName);
        var file = Directory.GetFiles(directory, "*.txt").Single();
        var wake = harness.Requests[^1].GetProperty("input").EnumerateArray().Last().GetProperty("content")[0].GetProperty("text").GetString();
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(wake, Does.Contain("Stopped.").And.Contain(file).And.Contain("final progress").And.Not.Contain("Beginning"));
        Assert.That(TokenHelper.EstimateTokenCount(wake), Is.LessThan(9000));
        Assert.That(await File.ReadAllTextAsync(file), Is.EqualTo(partial));
    }

    [AvaloniaTest]
    [TestCase(9000, 9000, 4000, 4000)]
    [TestCase(100, 7000, 100, 7000)]
    [TestCase(9000, 101, 7899, 101)]
    public async Task BackgroundJobs_WhenResultsWakeTogether_PersistTheDeliveredShares(
        int firstLength,
        int secondLength,
        int expectedFirst,
        int expectedSecond)
    {
        using var harness = new TestChatHarness();
        var root = harness.Root;
        // Each word is one token. The two boundary words also check head and tail retention.
        static string Page(int length) => $" start{string.Concat(Enumerable.Repeat(" sample", length - 2))} end";

        var outputs = new[] { Page(firstLength), Page(secondLength) };
        harness.ConfigureHandler((number, _, _) =>
        {
            if (number != 1) return Task.FromResult(CreateTextSseResponse("Noted."));

            for (var i = 0; i < outputs.Length; i++)
            {
                root.PendingInputs.EnqueueWakeNotification(new ChatBackgroundJobNotification(
                    $"job-{i}",
                    "web_extract",
                    "Read docs",
                    true,
                    outputs[i],
                    null,
                    DateTimeOffset.UtcNow));
            }

            return Task.FromResult(CreateTextSseResponse("Noted."));
        });

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Read both pages", []), harness.Assistant);
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(10));
        var input = harness.Requests[1].GetProperty("input");
        var wakes = input.EnumerateArray().TakeLast(2)
            .Select(step => step.GetProperty("content")[0].GetProperty("text").GetString() ?? string.Empty)
            .ToArray();
        var notifications = root.Data.SelectedNodes.Select(node => node.Message).OfType<BackgroundJobNotificationChatMessage>().ToArray();
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(wakes[0], Does.Contain("id=\"job-0\"").And.Contain(" start").And.Contain(" end"));
        Assert.That(wakes[1], Does.Contain("id=\"job-1\"").And.Contain(" start").And.Contain(" end"));
        Assert.That(notifications.Select(note => note.ToString()), Is.EqualTo(wakes));
        AssertBody(notifications[0].Output, outputs[0], expectedFirst);
        AssertBody(notifications[1].Output, outputs[1], expectedSecond);
        Assert.That(TokenHelper.EstimateTokenCount(input.ToString()), Is.LessThan(9000));

        static void AssertBody(string body, string output, int allocation)
        {
            // The omission notice is part of the shared budget, just like the retained words.
            Assert.That(TokenHelper.EstimateTokenCount(body), Is.EqualTo(allocation));
            if (TokenHelper.EstimateTokenCount(output) > allocation)
            {
                Assert.That(body, Does.Contain("output omitted"));
            }
            else
            {
                Assert.That(body, Is.EqualTo(output));
            }
        }
    }
}
