using System.Text.Json;
using Avalonia.Headless.NUnit;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Chat.Plugins.BuiltIn;
using Everywhere.Configuration;
using Everywhere.Harness;
using Everywhere.ProcessIsolation.Watchdog;
using Everywhere.Views;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Everywhere.Core.Tests.Harness;

public sealed partial class QueueAndSteerTests
{
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Terminal_WhenStoppedAfterWritingInBackground_PreservesInlineOutputOrOriginalLog(bool shouldSpill)
    {
        var settings = new Settings(Substitute.For<IServiceProvider>());
        var plugin = new TerminalPlugin(settings, Substitute.For<IWatchdogManager>(), NullLogger<TerminalPlugin>.Instance)
        {
            ForegroundBudget = TimeSpan.FromMilliseconds(300)
        };
        await using var harness = new TestChatHarness(plugin);
        harness.Settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(plugin)] = true;

        // Hold the output until after handoff. Both cases exceed the live preview; only
        // the longer stream evicts enough lines from scrollback to spill before Stop.
        var lines = shouldSpill ? 3500 : 120;
        var command = OperatingSystem.IsWindows()
            ? "Write-Output READY; $answer = Read-Host; Write-Output BEGIN; " +
              $"Write-Output (('1,2,3,4,5,6' + [Environment]::NewLine) * {lines}); " +
              """Write-Output "END=$answer"; Read-Host"""
            : "echo READY; read answer; echo BEGIN; " +
              $"printf '1,2,3,4,5,6%.0s\\n' {{1..{lines}}}; " +
              """echo "END=$answer"; read again""";
        var arguments = JsonSerializer.Serialize(new { description = "Write until stopped", command });
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("terminal-partial", "execute_in_terminal", arguments))
            : CreateTextSseResponse("Noted.")));

        var root = harness.Root;
        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Run the command", []), harness.Assistant);
        await WaitUntilAsync(() => !root.HasForegroundOperation &&
            root.BackgroundJobs.ActiveJobs.Any(job => job.ReadLiveOutput().Contains("READY", StringComparison.Ordinal)), TimeSpan.FromSeconds(15));
        var job = root.BackgroundJobs.ActiveJobs.Single();
        var block = job.SourceMessage?.DisplayBlocks.OfType<ChatPluginTerminalDisplayBlock>().Single()
            ?? throw new AssertionException("Expected a running terminal.");
        Assert.That(job.GetSpilledOutputs(), Is.Empty);
        await block.WriteInputAsync("resume\r");
        await WaitUntilAsync(() => job.ReadLiveOutput().Contains("END=resume", StringComparison.Ordinal), TimeSpan.FromSeconds(15));
        Assert.That(job.ReadLiveOutput(), Does.Not.Contain("BEGIN"));
        var spill = job.GetSpilledOutputs().SingleOrDefault();
        Assert.That(spill is not null, Is.EqualTo(shouldSpill));

        Assert.That(root.BackgroundJobs.TryStopJob(job.JobId), Is.True);
        await WaitUntilAsync(() => job.IsCompleted && !root.IsBusy, TimeSpan.FromSeconds(10));
        var wake = root.Data.SelectedNodes.Select(node => node.Message).OfType<BackgroundJobNotificationChatMessage>().Single();
        Assert.That(wake.IsSuccess, Is.False);
        Assert.That(wake.ErrorMessage, Is.EqualTo("Stopped."));
        Assert.That(wake.Output, Does.Contain("END=resume").And.Not.Contain("Exit code:"));
        Assert.That(job.Output, Is.EqualTo(wake.Output));

        var transcript = wake.Output;
        if (spill is not null)
        {
            var path = Path.Combine(root.WorkingDirectory, spill.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            var directory = Path.Combine(root.WorkingDirectory, ToolOutputWriter.OutputDirectoryName);
            Assert.That(Directory.GetFiles(directory).Single(), Is.EqualTo(path).And.EndWith(".log"));
            Assert.That(wake.Output, Does.Contain(path));
            transcript = await File.ReadAllTextAsync(path);
        }

        Assert.That(transcript, Does.Contain("BEGIN").And.Contain("END=resume"));
        Assert.That(transcript.Split('\n').Count(line => line == "1,2,3,4,5,6"), Is.EqualTo(lines));
    }

    // A recovery command can itself get stuck. Neither the steered PTY nor the one that
    // exhausted its foreground budget may prevent a third command from running.
    [AvaloniaTest]
    public async Task Terminal_WhenTwoCommandsDetach_CanRunAThirdAndStopBothThroughJobControl()
    {
        var settings = new Settings(Substitute.For<IServiceProvider>());
        var plugin = new TerminalPlugin(settings, Substitute.For<IWatchdogManager>(), NullLogger<TerminalPlugin>.Instance)
        {
            ForegroundBudget = TimeSpan.FromSeconds(5)
        };
        using var harness = new TestChatHarness(plugin, shouldIncludeEssentialPlugin: true);
        harness.Settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(plugin)] = true;
        var root = harness.Root;
        var presentation = root.Presentation;

        static string WaitForInput(string marker)
        {
            var command = OperatingSystem.IsWindows()
                ? $"Write-Output '{marker}'; Read-Host"
                : $"echo {marker}; read answer";
            return JsonSerializer.Serialize(new { description = marker, command });
        }

        harness.ConfigureHandler((number, _, _) => Task.FromResult(number switch
        {
            1 => CreateToolBatchSseResponse(("first", "execute_in_terminal", WaitForInput("FIRST_READY"))),
            2 => CreateToolBatchSseResponse(("recovery", "execute_in_terminal", WaitForInput("RECOVERY_READY"))),
            3 => CreateToolBatchSseResponse(("third", "execute_in_terminal", """{"description":"Check shell","command":"echo THIRD_OK"}""")),
            5 => CreateToolBatchSseResponse(root.BackgroundJobs.ActiveJobs.Select(job =>
            {
                var arguments = JsonSerializer.Serialize(new { action = "stop", jobId = job.JobId });
                return ($"stop-{job.JobId}", "manage_background_jobs", arguments);
            }).ToArray()),
            _ => CreateTextSseResponse("Noted.")
        }));

        try
        {
            await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Run the command", []), harness.Assistant);
            await WaitUntilAsync(() => presentation.Rows
                .OfType<ActivityGroupPresentationRow>()
                .SelectMany(group => group.Items.OfType<FunctionCallActivityItemPresentationRow>())
                .SelectMany(row => row.FunctionCall.DisplayBlocks)
                .OfType<ChatPluginTerminalDisplayBlock>()
                .Any(block => block.ReadLiveOutput()?.Contains("FIRST_READY", StringComparison.Ordinal) == true), TimeSpan.FromSeconds(15));
            Assert.That(root.BackgroundJobs.HasActiveJobs, Is.False);

            await harness.ChatService.SubmitMessageAsync(
                root,
                new UserChatMessage("Try a recovery command.", []),
                harness.Assistant,
                ChatInputDeliveryMode.Steer);
            // Only the first terminal is steered. The second must yield on its own.
            await WaitUntilAsync(() => !root.HasForegroundOperation && harness.Requests.Count == 4, TimeSpan.FromSeconds(20));

            var jobs = root.BackgroundJobs.ActiveJobs;
            Assert.That(jobs, Has.Count.EqualTo(2));
            Assert.That(jobs[0].ReadLiveOutput(), Does.Contain("FIRST_READY"));
            Assert.That(jobs[1].ReadLiveOutput(), Does.Contain("RECOVERY_READY"));
            var result = harness.Requests[3].GetProperty("input").EnumerateArray().Last();
            Assert.That(result.GetProperty("call_id").GetString(), Is.EqualTo("third"));
            Assert.That(result.GetProperty("result").ToString(), Does.Contain("THIRD_OK").And.Contain("Exit code: 0"));

            await harness.ChatService.SubmitMessageAsync(
                root,
                new UserChatMessage("Stop both waiting commands.", []),
                harness.Assistant,
                ChatInputDeliveryMode.Steer);
            await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(15));
            foreach (var job in jobs)
            {
                Assert.That(job.IsStopRequested, Is.True);
                Assert.That(job.ErrorMessage, Is.EqualTo("Stopped."));
            }
        }
        finally
        {
            await root.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
