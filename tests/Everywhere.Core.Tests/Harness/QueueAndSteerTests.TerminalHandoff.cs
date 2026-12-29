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
    [AvaloniaTest]
    public async Task Terminal_WhenSteeredAfterMultipleRuns_IncludesEarlierOutput()
    {
        var settings = new Settings(Substitute.For<IServiceProvider>());
        var plugin = new TerminalPlugin(settings, Substitute.For<IWatchdogManager>(), NullLogger<TerminalPlugin>.Instance)
        {
            ForegroundBudget = Timeout.InfiniteTimeSpan
        };
        using var harness = new TestChatHarness(plugin);
        harness.Settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(plugin)] = true;

        // Reproduce the OSC 633 command boundary of a line-by-line paste even on shells
        // that normally combine multiple pasted commands into a single terminal run.
        var command = OperatingSystem.IsWindows()
            ? "Write-Output FIRST; " +
              "[Console]::Write([char]27 + ']633;D;0' + [char]7 + [char]27 + ']633;C' + [char]7); " +
              "Write-Output SECOND; Read-Host"
            : """printf 'FIRST\n\033]633;D;0\007\033]633;C\007SECOND\n'; read answer""";
        var arguments = JsonSerializer.Serialize(new { description = "Run two commands", command });
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("terminal-runs", "execute_in_terminal", arguments))
            : CreateTextSseResponse("Noted.")));

        var root = harness.Root;
        var presentation = root.Presentation;
        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Run both commands", []), harness.Assistant);
        var block = default(ChatPluginTerminalDisplayBlock);
        await WaitUntilAsync(() =>
        {
            block = presentation.Rows
                .OfType<ActivityGroupPresentationRow>()
                .SelectMany(group => group.Items.OfType<FunctionCallActivityItemPresentationRow>())
                .SelectMany(row => row.FunctionCall.DisplayBlocks)
                .OfType<ChatPluginTerminalDisplayBlock>()
                .LastOrDefault();
            return block?.ReadLiveOutput()?.Contains("SECOND", StringComparison.Ordinal) == true;
        }, TimeSpan.FromSeconds(15));
        if (block is null) throw new AssertionException("Expected a running terminal.");

        await harness.ChatService.SubmitMessageAsync(
            root,
            new UserChatMessage("Continue with another step.", []),
            harness.Assistant,
            ChatInputDeliveryMode.Steer);
        await WaitUntilAsync(() => root.BackgroundJobs.HasActiveJobs && !root.HasForegroundOperation, TimeSpan.FromSeconds(5));
        var job = root.BackgroundJobs.ActiveJobs.Single();
        var handoff = job.SourceMessage?.Results.Single().Result as string;
        var preview = job.ReadLiveOutput();
        await block.WriteInputAsync("resume\r");
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(15));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(preview, Does.Contain("FIRST").And.Contain("SECOND"));
            Assert.That(handoff, Does.Contain(preview));
        }
    }
}
