using System.Text.Json;
using Avalonia.Headless.NUnit;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Chat.Plugins.BuiltIn;
using Everywhere.Configuration;
using Everywhere.ProcessIsolation.Watchdog;
using Everywhere.Views;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Everywhere.Core.Tests.Harness;

public sealed partial class QueueAndSteerTests
{
    // Regression: stop must drain pending PTY reads and release the entire owned process tree,
    // including when application shutdown cancels the root rather than an individual tool.
    [AvaloniaTest]
    [TestCase("global")]
    [TestCase("inline")]
    [TestCase("shutdown")]
    public async Task Terminal_WhenStoppedWithChildProcess_DrainsExecutionAndReleasesProcesses(string stopMode)
    {
        var settings = new Settings(Substitute.For<IServiceProvider>());
        var plugin = new TerminalPlugin(settings, Substitute.For<IWatchdogManager>(), NullLogger<TerminalPlugin>.Instance)
        {
            ForegroundBudget = Timeout.InfiniteTimeSpan
        };
        using var harness = new TestChatHarness(plugin);
        harness.Settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(plugin)] = true;
        var command = OperatingSystem.IsWindows()
            ? """Write-Output "parent=$PID"; & pwsh -NoProfile -Command 'Write-Output "child=$PID"; Start-Sleep -Seconds 90'"""
            : """echo "parent=$$"; sh -c 'echo "child=$$"; sleep 90'""";
        harness.ConfigureHandler((n, _, _) => Task.FromResult(n == 1
            ? CreateToolBatchSseResponse(("terminal-incident", "execute_in_terminal", JsonSerializer.Serialize(new { description = "Incident probe", command })))
            : CreateTextSseResponse("Stopped.")));
        var root = harness.Root;
        var presentation = root.Presentation;
        await harness.ChatService.SubmitMessageAsync(root, new UserChatMessage("Run read-only statistics", []), harness.Assistant, ChatInputDeliveryMode.Queue);
        await WaitUntilAsync(() => presentation.Rows.OfType<ActivityGroupPresentationRow>()
            .SelectMany(group => group.Items.OfType<FunctionCallActivityItemPresentationRow>())
            .Any(row => row.FunctionCall.DisplayBlocks.OfType<ChatPluginTerminalDisplayBlock>().Any()), TimeSpan.FromSeconds(15));
        var toolRow = presentation.Rows.OfType<ActivityGroupPresentationRow>()
            .SelectMany(group => group.Items.OfType<FunctionCallActivityItemPresentationRow>()).Last();
        var block = toolRow.FunctionCall.DisplayBlocks.OfType<ChatPluginTerminalDisplayBlock>().Single();
        await WaitUntilAsync(() => System.Text.RegularExpressions.Regex.IsMatch(block.ReadLiveOutput() ?? string.Empty, @"child=\d+"),
            TimeSpan.FromSeconds(10));
        var output = block.ReadLiveOutput() ?? throw new AssertionException("Expected terminal output.");
        var parentMatch = System.Text.RegularExpressions.Regex.Match(output, @"parent=(\d+)");
        var childMatch = System.Text.RegularExpressions.Regex.Match(output, @"child=(\d+)");
        using var parent = System.Diagnostics.Process.GetProcessById(int.Parse(parentMatch.Groups[1].Value));
        using var child = System.Diagnostics.Process.GetProcessById(int.Parse(childMatch.Groups[1].Value));
        if (stopMode == "global")
        {
            root.Cancel();
        }
        else if (stopMode == "inline")
        {
            var row = presentation.Rows.OfType<ActivityGroupPresentationRow>()
                .SelectMany(group => group.Items.OfType<FunctionCallActivityItemPresentationRow>()).Last();
            row.CancelCommand?.Execute(null);
        }
        else
        {
            await root.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(10));
        await root.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(block.FinishedAt, Is.Not.Null);
        Assert.That(block.FailureReasonKey, Is.EqualTo(new Everywhere.I18N.DynamicLocaleKey(Everywhere.Core.I18N.LocaleKey.TerminalView_Stopped)));
    }

    // Regression: stopping a detached background terminal job via ChatBackgroundJobManager.TryStopJob
    // must settle IsCompleted promptly and terminate the entire process tree instead of staying stuck in "Stopping".
    [AvaloniaTest]
    public async Task Terminal_WhenBackgroundedAndStoppedViaJobManager_CompletesJobAndReleasesProcessTree()
    {
        var settings = new Settings(Substitute.For<IServiceProvider>());
        var plugin = new TerminalPlugin(settings, Substitute.For<IWatchdogManager>(), NullLogger<TerminalPlugin>.Instance)
        {
            ForegroundBudget = TimeSpan.FromSeconds(1)
        };
        using var harness = new TestChatHarness(plugin);
        harness.Settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(plugin)] = true;
        var command = OperatingSystem.IsWindows()
            ? """Write-Output "parent=$PID"; & (Get-Process -Id $PID).Path -NoProfile -Command 'Write-Output "child=$PID"; Start-Sleep -Seconds 90'"""
            : """echo "parent=$$"; sh -c 'trap "" HUP; (trap "" HUP; sleep 90) & echo "child=$!"; wait'""";
        harness.ConfigureHandler((n, _, _) => Task.FromResult(n == 1
            ? CreateToolBatchSseResponse(("terminal-bg-stop", "execute_in_terminal", JsonSerializer.Serialize(new { description = "Background stop probe", command })))
            : CreateTextSseResponse("Background stopped.")));
        var root = harness.Root;
        var presentation = root.Presentation;
        await harness.ChatService.SubmitMessageAsync(root, new UserChatMessage("Run background task", []), harness.Assistant, ChatInputDeliveryMode.Queue);

        await WaitUntilAsync(() => root.BackgroundJobs.ActiveJobs.Count == 1, TimeSpan.FromSeconds(15));
        var job = root.BackgroundJobs.ActiveJobs.Single();

        await WaitUntilAsync(() => presentation.Rows.OfType<ActivityGroupPresentationRow>()
            .SelectMany(group => group.Items.OfType<FunctionCallActivityItemPresentationRow>())
            .Any(row => row.FunctionCall.DisplayBlocks.OfType<ChatPluginTerminalDisplayBlock>().Any()), TimeSpan.FromSeconds(15));
        var block = presentation.Rows.OfType<ActivityGroupPresentationRow>()
            .SelectMany(group => group.Items.OfType<FunctionCallActivityItemPresentationRow>())
            .Last()
            .FunctionCall.DisplayBlocks.OfType<ChatPluginTerminalDisplayBlock>()
            .Single();

        await WaitUntilAsync(
            () => System.Text.RegularExpressions.Regex.IsMatch(block.ReadLiveOutput() ?? string.Empty, @"parent=\d+") &&
                System.Text.RegularExpressions.Regex.IsMatch(block.ReadLiveOutput() ?? string.Empty, @"child=\d+"),
            TimeSpan.FromSeconds(10));

        var output = block.ReadLiveOutput() ?? throw new AssertionException("Expected terminal output.");
        var parentPid = int.Parse(System.Text.RegularExpressions.Regex.Match(output, @"parent=(\d+)").Groups[1].Value);
        var childPid = int.Parse(System.Text.RegularExpressions.Regex.Match(output, @"child=(\d+)").Groups[1].Value);

        Assert.That(root.BackgroundJobs.TryStopJob(job.JobId), Is.True);

        await WaitUntilAsync(() => job.IsCompleted, TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(10));
        await root.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));

        await WaitForProcessExitByIdAsync(parentPid, TimeSpan.FromSeconds(5));
        await WaitForProcessExitByIdAsync(childPid, TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(job.IsCompleted, Is.True);
            Assert.That(job.ErrorMessage, Is.EqualTo("Stopped."));
            Assert.That(block.FinishedAt, Is.Not.Null);
        });
    }

    private static async Task WaitForProcessExitByIdAsync(int pid, TimeSpan timeout)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            await process.WaitForExitAsync().WaitAsync(timeout);
        }
        catch (ArgumentException)
        {
            // Process already exited.
        }
    }
}