using System.IO.Pipes;
using System.Net;
using System.Reactive.Disposables;
using System.Text;
using System.Text.Json;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using DynamicData;
using Everywhere.AI;
using Everywhere.AI.Prompts;
using Everywhere.Automation;
using Everywhere.Chat;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;
using Everywhere.Chat.Plugins.BuiltIn;
using Everywhere.Chat.Plugins.BuiltIn.FileSystem;
using Everywhere.Cloud;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Core.Tests.Chat;
using Everywhere.Core.Tests.Statistics;
using Everywhere.Database;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.ProcessIsolation.Automation;
using Everywhere.ProcessIsolation.Hosting;
using Everywhere.ProcessIsolation.Roles;
using Everywhere.ProcessIsolation.Rpc;
using Everywhere.ProcessIsolation.Watchdog;
using Everywhere.Skills;
using Everywhere.Statistics;
using Everywhere.Storage;
using Everywhere.Views;
using Tabler.Avalonia;
using MessagePack;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using NSubstitute;

namespace Everywhere.Core.Tests.Harness;

/// <summary>
/// Covers busy submission queueing, mid-turn steering, opt-in backgroundable tools,
/// hidden background job management, and approval dialog independence.
/// </summary>
public sealed partial class QueueAndSteerTests
{
    [AvaloniaTest]
    public async Task Terminal_WhenForegroundBudgetExpires_DetachesPreservesInteractivePtyAndNotifiesFailureOnce()
    {
        var settings = new Settings(Substitute.For<IServiceProvider>());
        var plugin = new TerminalPlugin(settings, Substitute.For<IWatchdogManager>(), NullLogger<TerminalPlugin>.Instance)
        {
            ForegroundBudget = TimeSpan.FromMilliseconds(300)
        };
        Assert.That(
            new TerminalPlugin(settings, Substitute.For<IWatchdogManager>(), NullLogger<TerminalPlugin>.Instance).ForegroundBudget,
            Is.EqualTo(TimeSpan.FromSeconds(20)));
        using var harness = new TestChatHarness(plugin);
        harness.Settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(plugin)] = true;

        var command = OperatingSystem.IsWindows()
            ? """"Write-Output ('x' * 3000); Write-Output "50% pid=$PID"; $answer = Read-Host; Write-Output "done=$answer FINISHED pid=$PID"; cmd.exe /d /c "exit 23" """"
            : """printf '%03000d\n' 0; echo "50% pid=$$"; read answer; echo "done=$answer FINISHED pid=$$"; exit 23""";
        harness.ConfigureHandler((n, _, _) => Task.FromResult(n == 1
            ? CreateToolBatchSseResponse(("terminal-long", "execute_in_terminal", JsonSerializer.Serialize(new { description = "Install probe", command })))
            : CreateTextSseResponse("Noted.")));

        var root = harness.Root;
        await harness.ChatService.SubmitMessageAsync(root, new UserChatMessage("Run the test command", []), harness.Assistant, ChatInputDeliveryMode.Queue);
        ChatPluginTerminalDisplayBlock? block = null;
        await WaitUntilAsync(() =>
        {
            var candidate = root.BackgroundJobs.ActiveJobs.SingleOrDefault();
            block = candidate?.SourceMessage?.DisplayBlocks.OfType<ChatPluginTerminalDisplayBlock>().SingleOrDefault();
            return block is not null;
        }, TimeSpan.FromSeconds(15));
        var job = root.BackgroundJobs.ActiveJobs.Single();
        if (block is null) throw new InvalidOperationException("Expected terminal display block after detach.");

        await WaitUntilAsync(() => job.ReadLiveOutput().Contains("50% pid=", StringComparison.Ordinal), TimeSpan.FromSeconds(10));
        var progress = job.ReadLiveOutput();
        Assert.That(progress, Does.StartWith("[earlier output omitted]"));
        Assert.That(progress.Length, Is.LessThan(1100));
        var match = System.Text.RegularExpressions.Regex.Match(progress, @"50% pid=(\d+)");
        Assert.That(match.Success, Is.True);

        await block.WriteInputAsync("resume\r");

        await WaitUntilAsync(() => root.Data.SelectedNodes.Any(n => n.Message is BackgroundJobNotificationChatMessage), TimeSpan.FromSeconds(15));
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(10));
        var note = root.Data.SelectedNodes.Select(n => n.Message).OfType<BackgroundJobNotificationChatMessage>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(note.IsSuccess, Is.False);
            Assert.That(block.ExitCode, Is.EqualTo(23));
            Assert.That(note.Output, Does.Contain($"done=resume FINISHED pid={match.Groups[1].Value}"));
            Assert.That(note.Output, Does.Contain("Exit code: 23"));
            Assert.That(note.Output, Does.Contain(new string(OperatingSystem.IsWindows() ? 'x' : '0', 3000)));
            Assert.That(note.Output, Does.Not.Contain("[earlier output omitted]"));
            Assert.That(note.Output, Does.Not.Contain("The tool reported an error."));
            Assert.That(note.Output.Length, Is.GreaterThan(3000));
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Terminal_WhenSteeredAfterFirstOutput_SnapshotsLiveTextAndWakesWithCompleteOutput(bool shouldSpill)
    {
        var settings = new Settings(Substitute.For<IServiceProvider>());
        var plugin = new TerminalPlugin(settings, Substitute.For<IWatchdogManager>(), NullLogger<TerminalPlugin>.Instance)
        {
            ForegroundBudget = Timeout.InfiniteTimeSpan
        };
        using var harness = new TestChatHarness(plugin);
        harness.Settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(plugin)] = true;
        var command = OperatingSystem.IsWindows()
            ? """Write-Output "READY"; $answer = Read-Host; Write-Output "DONE=$answer";"""
            : """echo READY; read answer; echo "DONE=$answer";""";
        if (shouldSpill)
        {
            // The terminal streams evicted lines before completion and flushes its scrollback on exit.
            // Pass both the 2,000-line scrollback and the writer's token threshold before READY.
            var prefix = OperatingSystem.IsWindows()
                ? "Write-Output 'BEGIN'; Write-Output (('1,2,3,4,5,6' + [Environment]::NewLine) * 3500); "
                : "echo BEGIN; printf '1,2,3,4,5,6%.0s\\n' {1..3500}; ";
            command = prefix + command;
        }

        var arguments = JsonSerializer.Serialize(new { description = "Read input", command });
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("terminal-steer", "execute_in_terminal", arguments))
            : CreateTextSseResponse("Noted.")));

        var root = harness.Root;
        var presentation = root.Presentation;
        await harness.ChatService.SubmitMessageAsync(
            root,
            new UserChatMessage("Run the command", []),
            harness.Assistant,
            ChatInputDeliveryMode.Queue);

        var block = default(ChatPluginTerminalDisplayBlock);
        await WaitUntilAsync(() =>
        {
            block = presentation.Rows
                .OfType<ActivityGroupPresentationRow>()
                .SelectMany(group => group.Items.OfType<FunctionCallActivityItemPresentationRow>())
                .SelectMany(row => row.FunctionCall.DisplayBlocks)
                .OfType<ChatPluginTerminalDisplayBlock>()
                .SingleOrDefault();
            return block?.ReadLiveOutput()?.Contains("READY", StringComparison.Ordinal) == true;
        }, TimeSpan.FromSeconds(15));
        if (block is null) throw new AssertionException("Expected a running terminal.");

        await harness.ChatService.SubmitMessageAsync(
            root,
            new UserChatMessage("Work on the next step.", []),
            harness.Assistant,
            ChatInputDeliveryMode.Steer);
        await WaitUntilAsync(() => root.BackgroundJobs.HasActiveJobs && !root.HasForegroundOperation, TimeSpan.FromSeconds(5));
        var job = root.BackgroundJobs.ActiveJobs.Single();
        var handoff = job.SourceMessage?.Results.Single().Result as string;
        await block.WriteInputAsync("resume\r");
        await WaitUntilAsync(
            () => !root.IsBusy && root.Data.SelectedNodes.Any(node => node.Message is BackgroundJobNotificationChatMessage),
            TimeSpan.FromSeconds(15));
        var wake = root.Data.SelectedNodes
            .Select(node => node.Message)
            .OfType<BackgroundJobNotificationChatMessage>()
            .Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handoff, Does.Contain("Latest terminal output:").And.Contain("READY").And.Not.Contain("DONE=resume"));
            Assert.That(wake.IsSuccess, Is.True);
            Assert.That(wake.Output, Does.Contain("READY").And.Contain("DONE=resume").And.Contain("Exit code: 0"));
            Assert.That(wake.Output, Is.EqualTo(job.Output));
        }

        if (shouldSpill)
        {
            var outputDirectory = Path.Combine(root.WorkingDirectory, ToolOutputWriter.OutputDirectoryName);
            var path = Directory.GetFiles(outputDirectory, "*.log").Single();
            var full = await File.ReadAllTextAsync(path);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(handoff, Does.Contain(path).And.Not.Contain("BEGIN"));
                Assert.That(wake.Output, Does.Contain(path).And.Not.Contain("BEGIN"));
                Assert.That(full, Does.Contain("BEGIN").And.Contain("READY").And.Contain("DONE=resume").And.Contain("Exit code: 0"));
            }
        }
    }

    [AvaloniaTest]
    public async Task Terminal_WhenStoppedAfterDetach_KillsProcessMarksStoppedAndRetainsPartialOutput()
    {
        var settings = new Settings(Substitute.For<IServiceProvider>());
        var plugin = new TerminalPlugin(settings, Substitute.For<IWatchdogManager>(), NullLogger<TerminalPlugin>.Instance)
        {
            ForegroundBudget = TimeSpan.FromMilliseconds(300)
        };
        using var harness = new TestChatHarness(plugin);
        harness.Settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(plugin)] = true;
        var command = OperatingSystem.IsWindows() ? """Write-Output "pid=$PID"; Start-Sleep -Seconds 90""" : """echo "pid=$$"; sleep 90""";
        harness.ConfigureHandler((n, _, _) => Task.FromResult(n == 1
            ? CreateToolBatchSseResponse(("terminal-stop", "execute_in_terminal", JsonSerializer.Serialize(new { description = "Stop probe", command })))
            : CreateTextSseResponse("Noted.")));

        var root = harness.Root;
        await harness.ChatService.SubmitMessageAsync(root, new UserChatMessage("Run until stopped", []), harness.Assistant, ChatInputDeliveryMode.Queue);
        ChatPluginTerminalDisplayBlock? block = null;
        await WaitUntilAsync(() =>
        {
            var candidate = root.BackgroundJobs.ActiveJobs.SingleOrDefault();
            block = candidate?.SourceMessage?.DisplayBlocks.OfType<ChatPluginTerminalDisplayBlock>().SingleOrDefault();
            return block is not null;
        }, TimeSpan.FromSeconds(15));
        var job = root.BackgroundJobs.ActiveJobs.Single();
        if (block is null) throw new InvalidOperationException("Expected terminal display block after detach.");

        await WaitUntilAsync(() => System.Text.RegularExpressions.Regex.IsMatch(job.ReadLiveOutput(), @"pid=\d+"), TimeSpan.FromSeconds(10));
        var match = System.Text.RegularExpressions.Regex.Match(job.ReadLiveOutput(), @"pid=(\d+)");
        Assert.That(match.Success, Is.True);
        using var process = System.Diagnostics.Process.GetProcessById(int.Parse(match.Groups[1].Value));

        job.RequestStop();
        await WaitUntilAsync(() => job.IsCompleted && !root.IsBusy, TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(job.IsSuccess, Is.False);
            Assert.That(job.ErrorMessage, Is.EqualTo("Stopped."));
            Assert.That(job.Output, Does.Contain(match.Value));
            Assert.That(block.FailureReasonKey, Is.EqualTo(new DynamicLocaleKey(Everywhere.Core.I18N.LocaleKey.TerminalView_Stopped)));
        });
    }

    [AvaloniaTest]
    public async Task InvokeFunctions_WhenForegroundCanceledAfterDetach_KeepsBackgroundJobAliveWithoutCanceledErrorOnMessage()
    {
        var raceTriggered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolRelease = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken capturedToolToken = default;
        var didDetach = false;
        var isBackgrounded = false;
        RootChatContext? rootRef = null;

        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, ct) =>
        {
            capturedToolToken = ct;
            didDetach = execution.TryMoveToBackground();
            isBackgrounded = execution.IsBackgrounded;
            if (rootRef is null) throw new InvalidOperationException("RootChatContext was not initialized.");
            rootRef.Root.CancelOperation(rootRef);
            raceTriggered.TrySetResult();
            return await toolRelease.Task.WaitAsync(ct);
        });
        using var harness = new TestChatHarness(extraPlugin: plugin);
        harness.ConfigureHandler((n, _, _) => Task.FromResult(n == 1
            ? CreateToolBatchSseResponse(("c-race", "consent_probe", "{}"))
            : CreateTextSseResponse("Done.")));

        var root = harness.Root;
        rootRef = root;
        await harness.ChatService.SubmitMessageAsync(root, new UserChatMessage("Start detach race", []), harness.Assistant, ChatInputDeliveryMode.Queue);
        await raceTriggered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => root.BackgroundJobs.ActiveJobs.Count == 1 && !root.HasForegroundOperation && root.IsBusy, TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        var job = root.BackgroundJobs.ActiveJobs.Single();
        var callMessage = job.SourceMessage;
        Assert.Multiple(() =>
        {
            Assert.That(didDetach, Is.True);
            Assert.That(isBackgrounded, Is.True);
            Assert.That(capturedToolToken.IsCancellationRequested, Is.False);
            Assert.That(callMessage, Is.Not.Null);
            if (callMessage is not null)
            {
                Assert.That(callMessage.ErrorMessageKey, Is.Null);
            }
        });

        toolRelease.TrySetResult("bg survived cancel");
        await WaitUntilAsync(() => job.IsCompleted && !root.IsBusy, TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(job.IsSuccess, Is.True);
            Assert.That(job.Output, Is.EqualTo("bg survived cancel"));
        });
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task ManageSubagent_WhenStoppedWithPartialOutput_PreservesAgentIdAndReason(bool shouldDetach)
    {
        var text = $"Beginning{string.Concat(Enumerable.Repeat(" sample", 24000))} partial subagent answer";
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new SteerTestPlugin(onConsentTool: async (_, _, ct) =>
        {
            childStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return "unreachable";
        });
        await using var harness = new TestChatHarness(plugin, shouldIncludeEssentialPlugin: true);
        harness.ConfigureHandler((number, body, _) =>
        {
            if (number == 1)
            {
                var args = JsonSerializer.Serialize(new
                {
                    action = "spawn",
                    title = "Check",
                    prompt = "Check the file",
                    runInBackground = shouldDetach
                });
                return Task.FromResult(CreateToolBatchSseResponse(("sub", "manage_subagent", args)));
            }

            if (body.GetRawText().Contains("Parent request", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateTextSseResponse("Noted."));
            }

            return Task.FromResult(BuildSse([
                JsonSerializer.Serialize(new
                {
                    event_type = "step.start",
                    index = 0,
                    step = new { type = "model_output", content = new[] { new { type = "text", text } } }
                }),
                """{"event_type":"step.stop","index":0}""",
                """{"event_type":"step.start","index":1,"step":{"type":"function_call","id":"probe","name":"consent_probe","arguments":{}}}""",
                """{"event_type":"step.stop","index":1}""",
                """{"event_type":"interaction.completed","interaction":{"id":"child","status":"requires_action"}}"""
            ]));
        });

        var root = harness.Root;
        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Parent request", []), harness.Assistant);
        await childStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var agentId = root.Data.Subagents.Keys.Single();
        if (shouldDetach)
        {
            await WaitUntilAsync(() => root.BackgroundJobs.ActiveJobs.Count == 1, TimeSpan.FromSeconds(5));
            root.BackgroundJobs.ActiveJobs.Single().RequestStop();
        }
        else
        {
            root.CancelOperation(root.GetSubagent(agentId));
        }

        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));
        var file = Directory.GetFiles(Path.Combine(root.WorkingDirectory, ToolOutputWriter.OutputDirectoryName)).Single();
        Assert.That(await File.ReadAllTextAsync(file), Does.Contain(text));
        if (shouldDetach)
        {
            var job = root.BackgroundJobs.ListJobs().Single();
            using var assertions = Assert.EnterMultipleScope();
            Assert.That(job.IsSuccess, Is.False);
            Assert.That(job.ErrorMessage, Is.EqualTo("Stopped."));
            Assert.That(job.Output, Does.Contain("partial subagent answer").And.Contain(agentId.ToString("D")));
        }
        else
        {
            // No handoff preceded this result. The parent must be able to resume without reading the file.
            var step = harness.Requests[^1].GetProperty("input").EnumerateArray().Last();
            var preview = GetToolResultText(step);
            using var assertions = Assert.EnterMultipleScope();
            Assert.That(step.GetProperty("is_error").GetBoolean(), Is.True);
            Assert.That(preview, Does.Contain("Stopped.").And.Contain(agentId.ToString("D")));
            Assert.That(preview, Does.Contain(file).And.Contain("partial subagent answer").And.Not.Contain("Beginning"));
        }
    }

    [AvaloniaTest]
    public async Task ManageSubagent_WhenSteered_RejectsConcurrentContinuationAndAllowsReuseAfterStop()
    {
        await using var harness = new TestChatHarness(shouldIncludeEssentialPlugin: true);
        var root = harness.Root;
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ConfigureHandler(async (number, _, ct) =>
        {
            if (number == 1)
            {
                return CreateToolBatchSseResponse((
                    "spawn",
                    "manage_subagent",
                    """{"action":"spawn","title":"Research","prompt":"Check the file"}"""));
            }

            if (number == 2)
            {
                childStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            // Steer must release execution order: neither call may queue behind the blocked child.
            var agentId = root.Data.Subagents.Keys.Single();
            return number switch
            {
                3 => CreateToolBatchSseResponse((
                    "busy",
                    "manage_subagent",
                    JsonSerializer.Serialize(new { action = "continue", agentId, prompt = "Do not start" }))),
                4 => CreateToolBatchSseResponse((
                    "stop",
                    "manage_subagent",
                    JsonSerializer.Serialize(new { action = "stop", agentId }))),
                _ => CreateTextSseResponse("Noted.")
            };
        });

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Delegate this", []), harness.Assistant);
        await childStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var agent = root.GetSubagent(root.Data.Subagents.Keys.Single());
        Assert.That(root.BackgroundJobs.ListJobs(), Is.Empty);
        await harness.ChatService.SubmitMessageAsync(
            root,
            new UserChatMessage("If the agent is busy, stop it", []),
            harness.Assistant,
            ChatInputDeliveryMode.Steer);
        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(5));

        var job = root.BackgroundJobs.ListJobs().Single();
        var id = agent.Data.Metadata.Id;
        var rejection = harness.Requests[3].GetProperty("input").EnumerateArray()
            .Single(step => step.GetProperty("type").GetString() == "function_result" &&
                step.GetProperty("call_id").GetString() == "busy");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Requests[2].GetProperty("input").ToString(), Does.Contain(job.JobId).And.Contain(id.ToString("D")));
            Assert.That(rejection.GetProperty("is_error").GetBoolean(), Is.True);
            Assert.That(GetToolResultText(rejection), Does.Contain(id.ToString("D")).And.Contain("already running").IgnoreCase);
            Assert.That(harness.Requests[4].GetProperty("input").ToString(), Does.Contain("Stop requested").IgnoreCase);
            Assert.That(job.Status, Is.EqualTo("canceled"));
            Assert.That(agent.Data.GetAllNodes().Count(node => node.IsTurnStart), Is.EqualTo(1));
        }

        var previousRequests = harness.Requests.Count;
        var resume = JsonSerializer.Serialize(new { action = "continue", agentId = id, prompt = "Finish the check" });
        harness.ConfigureHandler((number, _, _) => Task.FromResult((number - previousRequests) switch
        {
            1 => CreateToolBatchSseResponse(("resume", "manage_subagent", resume)),
            2 => CreateTextSseResponse("Child resumed."),
            _ => CreateTextSseResponse("Done.")
        }));
        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Resume the task", []), harness.Assistant);
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(5));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.GetSubagent(id), Is.SameAs(agent));
            Assert.That(agent.Data.SelectedTurns, Has.Count.EqualTo(2));
            Assert.That(harness.Requests[^1].GetProperty("input").ToString(), Does.Contain("Child resumed."));
            Assert.That(root.BackgroundJobs.ListJobs(), Has.Count.EqualTo(1));
        }
    }

    [AvaloniaTest]
    public async Task ManageSubagent_WhenQueuedContinuationIsUnavailable_ReportsFailure()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, token) =>
        {
            execution.TryMoveToBackground();
            await release.Task.WaitAsync(token);
            return "Ready";
        });
        await using var harness = new TestChatHarness(plugin, shouldIncludeEssentialPlugin: true);
        var root = harness.Root;
        var agentId = Guid.NewGuid();
        var args = JsonSerializer.Serialize(new { action = "continue", agentId, prompt = "Finish the check" });
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("first", "consent_probe", "{}"), ("resume", "manage_subagent", args))
            : CreateTextSseResponse("Noted.")));

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Resume the task", []), harness.Assistant);
        try
        {
            await WaitUntilAsync(() => !root.HasForegroundOperation && root.BackgroundJobs.ActiveJobs.Count == 2, TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.TrySetResult();
        }

        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(5));
        var job = root.BackgroundJobs.ListJobs().Single(item => item.ToolName == "manage_subagent");
        var wake = root.Data.SelectedNodes.Select(node => node.Message)
            .OfType<BackgroundJobNotificationChatMessage>()
            .Single(message => message.JobId == job.JobId);
        var invocation = harness.Statistics.ReceivedCalls().SelectMany(call => call.GetArguments())
            .OfType<StatisticsToolInvocationDraft>()
            .Single(draft => draft.FunctionName == "manage_subagent");
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(job.Status, Is.EqualTo("failed"));
        Assert.That(wake.IsSuccess, Is.False);
        Assert.That(wake.Output, Does.Contain(agentId.ToString("D")).And.Contain("not available"));
        await harness.Statistics.Received(1).CompleteToolInvocationAsync(
            invocation.Id,
            StatisticsToolInvocationStatus.Error,
            Arg.Any<DateTimeOffset>(),
            Arg.Any<CancellationToken>());
    }

    [AvaloniaTest]
    public async Task ManageSubagent_WhenRunInBackgroundIsTrue_DetachesImmediatelyWithDisplayBlockAndWakesOnCompletion()
    {
        await using var harness = new TestChatHarness(shouldIncludeEssentialPlugin: true);

        var subagentRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subagentRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.ConfigureHandler(async (_, body, ct) =>
        {
            var bodyText = body.GetRawText();
            if (!bodyText.Contains("Parent background subagent start", StringComparison.Ordinal))
            {
                subagentRequestStarted.TrySetResult();
                await subagentRelease.Task.WaitAsync(ct);
                return CreateTextSseResponse("Subagent result ready");
            }

            if (bodyText.Contains("Subagent result ready", StringComparison.Ordinal))
            {
                return CreateTextSseResponse("Final parent answer with subagent result.");
            }

            if (bodyText.Contains("job_id: bg-", StringComparison.Ordinal))
            {
                return CreateTextSseResponse("Waiting for background subagent.");
            }

            return CreateToolBatchSseResponse((
                "c-subagent-bg",
                "manage_subagent",
                JsonSerializer.Serialize(new
                {
                    action = "spawn",
                    prompt = "Inspect background subtask",
                    title = "Background research",
                    runInBackground = true
                })));
        });

        var root = harness.Root;
        await harness.ChatService.SubmitMessageAsync(
            root,
            new UserChatMessage("Parent background subagent start", []),
            harness.Assistant,
            ChatInputDeliveryMode.Queue);

        await subagentRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => !root.HasForegroundOperation && root.IsBusy && root.BackgroundJobs.ActiveJobs.Count == 1, TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        var job = root.BackgroundJobs.ActiveJobs.Single();
        try
        {
            var reference = job.SourceMessage?.DisplayBlocks.OfType<ChatPluginSubagentReferenceBlock>().Single()
                ?? throw new AssertionException("Missing subagent reference.");
            var agent = root.GetSubagent(reference.AgentId);

            // The child and the parent's continuation can reach the provider in either order.
            var parentContinuation = harness.Requests.Skip(1)
                .Select(request => request.GetProperty("input").ToString())
                .Single(input => input.Contains("Parent background subagent start", StringComparison.Ordinal));
            using var assertions = Assert.EnterMultipleScope();
            Assert.That(parentContinuation, Does.Contain($"job_id: {job.JobId}"));
            Assert.That(parentContinuation, Does.Contain(reference.AgentId.ToString("D")));
            Assert.That(job.ToolName, Is.EqualTo("manage_subagent"));
            Assert.That(job.Label, Is.EqualTo("Background research"));
            Assert.That(agent.Data.SelectedTurns.Single().Id, Is.EqualTo(reference.TurnId));
            Assert.That(root.CanChangeBranch, Is.False);
        }
        finally
        {
            subagentRelease.TrySetResult();
        }

        await WaitUntilAsync(
            () => !root.IsBusy && root.Data.SelectedNodes.Any(n => n.Message is BackgroundJobNotificationChatMessage),
            TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        var notification = root.Data.SelectedNodes.Select(n => n.Message).OfType<BackgroundJobNotificationChatMessage>().Single();
        var finalAssistantText = root.Data.SelectedNodes
            .Select(n => n.Message)
            .OfType<AssistantChatMessage>()
            .Last()
            .ToString();
        Assert.Multiple(() =>
        {
            Assert.That(job.IsCompleted, Is.True);
            Assert.That(job.IsSuccess, Is.True);
            Assert.That(notification.JobId, Is.EqualTo(job.JobId));
            Assert.That(notification.IsSuccess, Is.True);
            Assert.That(notification.Output, Does.Contain("Subagent result ready"));
            Assert.That(finalAssistantText, Does.Contain("Final parent answer with subagent result."));
        });
    }

    [AvaloniaTest]
    public async Task ManageSubagent_WhenRunInBackgroundIsFalse_WaitsInForegroundAndReturnsOutputDirectly()
    {
        await using var harness = new TestChatHarness(shouldIncludeEssentialPlugin: true);

        var subagentRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subagentRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.ConfigureHandler(async (_, body, ct) =>
        {
            var bodyText = body.GetRawText();
            if (!bodyText.Contains("Parent foreground subagent start", StringComparison.Ordinal))
            {
                subagentRequestStarted.TrySetResult();
                await subagentRelease.Task.WaitAsync(ct);
                return CreateTextSseResponse("Foreground subagent output");
            }

            if (bodyText.Contains("Foreground subagent output", StringComparison.Ordinal))
            {
                return CreateTextSseResponse("Parent finished using direct subagent output.");
            }

            return CreateToolBatchSseResponse((
                "c-subagent-fg",
                "manage_subagent",
                JsonSerializer.Serialize(new
                {
                    action = "spawn",
                    prompt = "Inspect foreground subtask",
                    title = "Foreground research"
                })));
        });

        var root = harness.Root;
        await harness.ChatService.SubmitMessageAsync(
            root,
            new UserChatMessage("Parent foreground subagent start", []),
            harness.Assistant,
            ChatInputDeliveryMode.Queue);

        await subagentRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(root.HasForegroundOperation, Is.True);
            Assert.That(root.BackgroundJobs.ActiveJobs, Is.Empty);
        });

        subagentRelease.TrySetResult();
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        var call = root.Data.SelectedNodes
            .Select(n => n.Message)
            .OfType<AssistantChatMessage>()
            .SelectMany(m => m.Items)
            .OfType<AssistantChatMessageFunctionCallSpan>()
            .SelectMany(s => s.FunctionCalls)
            .Single();
        var reference = call.DisplayBlocks.OfType<ChatPluginSubagentReferenceBlock>().Single();
        var toolResultText = call.Results.Single().Result?.ToString();
        var finalAssistantText = root.Data.SelectedNodes
            .Select(n => n.Message)
            .OfType<AssistantChatMessage>()
            .Last()
            .ToString();
        Assert.Multiple(() =>
        {
            Assert.That(root.BackgroundJobs.ListJobs(), Is.Empty);
            Assert.That(root.Data.SelectedNodes.Any(n => n.Message is BackgroundJobNotificationChatMessage), Is.False);
            Assert.That(toolResultText, Does.Contain(reference.AgentId.ToString("D")).And.Contain("Foreground subagent output"));
            Assert.That(root.GetSubagent(reference.AgentId).Data.SelectedTurns.Single().Id, Is.EqualTo(reference.TurnId));
            Assert.That(finalAssistantText, Does.Contain("Parent finished using direct subagent output."));
        });
    }

    [AvaloniaTest]
    public async Task SubmitMessage_WhenBusyAndQueued_DrainsSequentiallyWithPreservedPrefix()
    {
        using var harness = new TestChatHarness();
        var root = harness.Root;
        var turn1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowTurn1Finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.ConfigureHandler(async (requestCount, _, token) =>
        {
            if (requestCount == 1)
            {
                turn1Started.TrySetResult();
                await allowTurn1Finish.Task.WaitAsync(token);
                return CreateTextSseResponse("Reply 1");
            }

            return CreateTextSseResponse("Reply 2");
        });

        var accepted1 = await harness.ChatService.SubmitMessageAsync(
            root,
            new UserChatMessage("Turn 1", []),
            harness.Assistant,
            ChatInputDeliveryMode.Queue);
        Assert.That(accepted1, Is.True);

        await turn1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var diagnostics = string.Join(" | ", root.Data.SelectedNodes.Select(n => $"{n.Message.Kind}:{n.Message.ToString()}:Err={((n.Message as AssistantChatMessage)?.Error?.Message ?? "none")}"));
        Assert.That(root.IsBusy, Is.True, $"Diagnostics: {diagnostics}; Logs: {string.Join(" ; ", harness.Logs)}");

        var accepted2 = await harness.ChatService.SubmitMessageAsync(
            root,
            new UserChatMessage("Turn 2", []),
            harness.Assistant,
            ChatInputDeliveryMode.Queue);
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(accepted2, Is.True);
            Assert.That(root.PendingInputs.WaitingCount, Is.EqualTo(1));
            Assert.That(root.PendingInputs.WaitingItems, Has.Count.EqualTo(1));
            Assert.That(root.PendingInputs.WaitingItems[0].DeliveryMode, Is.EqualTo(ChatInputDeliveryMode.Queue));
            // Queued messages must not pollute ChatData until drained (Root + User1 + Assistant1 = 3).
            Assert.That(root.Data.SelectedNodes.Count, Is.EqualTo(3));
        });

        allowTurn1Finish.TrySetResult();
        await WaitUntilAsync(() => !root.IsBusy && harness.Requests.Count == 2, TimeSpan.FromSeconds(5));

        var nodes = root.Data.SelectedNodes;
        Assert.Multiple(() =>
        {
            Assert.That(root.PendingInputs.WaitingCount, Is.EqualTo(0));
            Assert.That(root.IsBusy, Is.False);
            Assert.That(nodes, Has.Count.EqualTo(5));
            Assert.That(((UserChatMessage)nodes[1].Message).Content, Is.EqualTo("Turn 1"));
            Assert.That(((UserChatMessage)nodes[1].Message).DeliveryMode, Is.Null);
            Assert.That(nodes[2].Message.ToString(), Is.EqualTo("Reply 1"));
            Assert.That(((UserChatMessage)nodes[3].Message).Content, Is.EqualTo("Turn 2"));
            Assert.That(((UserChatMessage)nodes[3].Message).DeliveryMode, Is.EqualTo(ChatInputDeliveryMode.Queue));
            Assert.That(nodes[4].Message.ToString(), Is.EqualTo("Reply 2"));

            // Prefix check: system instruction remains identical across Turn 1 and Turn 2 requests.
            Assert.That(harness.Requests, Has.Count.EqualTo(2));
            Assert.That(
                harness.Requests[0].GetProperty("system_instruction").GetString(),
                Is.EqualTo(harness.Requests[1].GetProperty("system_instruction").GetString()));
        });
    }

    [AvaloniaTest]
    public async Task Cancel_WhenQueuedItemsExist_PausesAutoDrainAndPreservesItemsUntilResumed()
    {
        using var harness = new TestChatHarness();
        var root = harness.Root;
        var turn1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.ConfigureHandler(async (requestCount, _, token) =>
        {
            if (requestCount == 1)
            {
                turn1Started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return CreateTextSseResponse($"Resumed reply {requestCount}");
        });

        await harness.ChatService.SubmitMessageAsync(
            root,
            new UserChatMessage("Initial", []),
            harness.Assistant,
            ChatInputDeliveryMode.Queue);
        await turn1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await harness.ChatService.SubmitMessageAsync(
            root,
            new UserChatMessage("Queued after cancel", []),
            harness.Assistant,
            ChatInputDeliveryMode.Queue);

        root.Cancel();
        await WaitUntilAsync(() => !root.HasForegroundOperation, TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(root.IsBusy, Is.False);
            Assert.That(root.PendingInputs.IsDrainPaused, Is.True);
            Assert.That(root.PendingInputs.WaitingCount, Is.EqualTo(1));
            Assert.That(harness.Requests, Has.Count.EqualTo(1));
        });

        Assert.That(harness.ChatService.ResumePendingInputs(root), Is.True);
        await WaitUntilAsync(() => !root.IsBusy && harness.Requests.Count == 2, TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(root.PendingInputs.IsDrainPaused, Is.False);
            Assert.That(root.PendingInputs.WaitingCount, Is.EqualTo(0));
            Assert.That(harness.Requests, Has.Count.EqualTo(2));
            Assert.That(root.Data.SelectedNodes.OfType<ChatMessageNode>().Count(n => n.Message is UserChatMessage), Is.EqualTo(2));
        });
    }

    [AvaloniaTest]
    public async Task Steer_WhenBackgroundableAndSerialToolsAreBatched_DetachesRunningSkipsUnstartedAndSuppressesNoResponse()
    {
        var toolStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowToolComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serialToolCalls = 0;

        var testPlugin = new SteerTestPlugin(
            onBackgroundTool: async ct =>
            {
                toolStarted.TrySetResult();
                await allowToolComplete.Task.WaitAsync(ct);
                return "background finished value";
            },
            onSerialTool: () =>
            {
                serialToolCalls++;
                return "should never run";
            });

        using var harness = new TestChatHarness(testPlugin);
        var root = harness.Root;

        harness.ConfigureHandler((requestCount, _, _) =>
        {
            return Task.FromResult(requestCount switch
            {
                1 => CreateToolBatchSseResponse(
                    ("call-bg", "bg_probe", """{"title":"long task"}"""),
                    ("call-serial", "serial_probe", "{}")),
                2 => CreateTextSseResponse("Handled steer while bg runs."),
                _ => CreateTextSseResponse("Acknowledged background result.")
            });
        });

        await harness.ChatService.SubmitMessageAsync(
            root,
            new UserChatMessage("Run work", []),
            harness.Assistant,
            ChatInputDeliveryMode.Queue);

        await toolStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Send a Steer while bg_probe is running and serial_probe is waiting behind it.
        await harness.ChatService.SubmitMessageAsync(
            root,
            new UserChatMessage("Switch topic", []),
            harness.Assistant,
            ChatInputDeliveryMode.Steer);

        await WaitUntilAsync(
            () => !root.HasForegroundOperation && root.BackgroundJobs.HasActiveJobs && harness.Requests.Count == 2,
            TimeSpan.FromSeconds(5));

        var nodesDuringBg = root.Data.SelectedNodes.ToArray();
        var firstAssistant = nodesDuringBg.Select(static n => n.Message).OfType<AssistantChatMessage>().First();
        var functionSpan = firstAssistant.Items.OfType<AssistantChatMessageFunctionCallSpan>().Single();
        var bgMessage = functionSpan.FunctionCalls[0];
        var skippedMessage = functionSpan.FunctionCalls[1];
        var job = root.BackgroundJobs.ActiveJobs.Single();

        Assert.Multiple(() =>
        {
            // serial_probe was skipped and paired cleanly with a synthetic skipped result.
            Assert.That(serialToolCalls, Is.EqualTo(0));
            Assert.That(bgMessage.IsBusy, Is.False);
            Assert.That(bgMessage.Results[0].Result?.ToString(), Does.Contain($"job_id: {job.JobId}"));
            Assert.That(skippedMessage.IsBusy, Is.False);
            Assert.That(skippedMessage.Results[0].Result?.ToString(), Does.Contain("steering"));

            // Steer user message & reply already committed while background job stays alive.
            Assert.That(root.BackgroundJobs.ActiveJobs, Has.Count.EqualTo(1));
            Assert.That(root.HasForegroundOperation, Is.False);
            Assert.That(root.IsBusy, Is.True);
            Assert.That(root.HasWork, Is.True);
            Assert.That(nodesDuringBg.Any(n => n.Message is UserChatMessage { Content: "Switch topic", DeliveryMode: ChatInputDeliveryMode.Steer }), Is.True);
            Assert.That(nodesDuringBg[^1].Message.ToString(), Is.EqualTo("Handled steer while bg runs."));
        });

        // Presentation check: tool-only firstAssistant with steered follow-up must NOT show NoResponse row.
        var presentation = root.Presentation;
        Dispatcher.UIThread.RunJobs();
        Assert.That(presentation.Rows.OfType<NoResponsePresentationRow>(), Is.Empty);

        // Now let the detached background job complete -> session wakes automatically cleanly.
        allowToolComplete.TrySetResult();
        await WaitUntilAsync(() => !root.IsBusy && harness.Requests.Count == 3, TimeSpan.FromSeconds(5));

        var finalNodes = root.Data.SelectedNodes.ToArray();
        var wakeDiag = string.Join(" | ", finalNodes.Select(n => $"{n.Message.Kind}:{n.Message.ToString()}:Err={((n.Message as AssistantChatMessage)?.Error?.Message ?? ((n.Message as AssistantChatMessage)?.ErrorMessageKey?.ToString() ?? "none"))}"));
        Assert.Multiple(() =>
        {
            Assert.That(root.BackgroundJobs.ActiveJobs, Is.Empty);
            Assert.That(finalNodes.OfType<ChatMessageNode>().Any(n => n.Message is BackgroundJobNotificationChatMessage), Is.True);
            var notification = finalNodes.Select(n => n.Message).OfType<BackgroundJobNotificationChatMessage>().Single();
            Assert.That(notification.JobId, Is.EqualTo(job.JobId));
            Assert.That(notification.Label, Is.EqualTo("long task"));
            Assert.That(notification.IsSuccess, Is.True);
            Assert.That(notification.Output, Is.EqualTo("background finished value"));
            Assert.That(finalNodes[^1].Message.ToString(), Is.EqualTo("Acknowledged background result."), $"Diag: {wakeDiag}; Logs: {string.Join(" ; ", harness.Logs)}");
        });
    }

    [AvaloniaTest]
    public async Task ApprovalDialogs_WhenToolDetachesAndForegroundEnds_HumanConsentAndAutoReviewRemainWorking()
    {
        // Part A: Human consent stays open after moving tool to background and completing foreground turn.
        var consentRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var testPlugin = new SteerTestPlugin(
            onConsentTool: async (ui, _, ct) =>
            {
                consentRequested.TrySetResult();
                var result = await ui.RequestConsentAsync(
                    "custom.perm",
                    new DirectLocaleKey("Confirm background permission"),
                    cancellationToken: ct);
                return result.IsAccepted ? "consent accepted" : "consent denied";
            });

        using (var harness = new TestChatHarness(testPlugin, ToolApprovalMode.Ask))
        {
            var root = harness.Root;
            harness.ConfigureHandler((requestCount, _, _) => Task.FromResult(requestCount switch
            {
                1 => CreateToolBatchSseResponse(("call-consent", "consent_probe", "{}")),
                2 => CreateTextSseResponse("Moved consent tool to background."),
                _ => CreateTextSseResponse("Background tool got approval.")
            }));

            await harness.ChatService.SubmitMessageAsync(
                root,
                new UserChatMessage("Run consent tool", []),
                harness.Assistant,
                ChatInputDeliveryMode.Queue);

            await WaitForConsentItemAsync(root, TimeSpan.FromSeconds(5));
            Assert.That(root.UserInterfaceBroker.ChatPluginUserInterfaceItems.OfType<ChatPluginUserInterfaceConsentRequestItem>().Count(), Is.EqualTo(1));

            // Steer detaches consent_probe to background and finishes foreground turn while outer consent dialog stays open.
            await harness.ChatService.SubmitMessageAsync(
                root,
                new UserChatMessage("Continue in background", []),
                harness.Assistant,
                ChatInputDeliveryMode.Steer);

            await WaitUntilAsync(
                () => !root.HasForegroundOperation && root.BackgroundJobs.HasActiveJobs && harness.Requests.Count == 2,
                TimeSpan.FromSeconds(5));

            // Human consent item on SharedUserInterfaceBroker must STILL be open and NOT canceled!
            var openConsent = root.UserInterfaceBroker.ChatPluginUserInterfaceItems
                .OfType<ChatPluginUserInterfaceConsentRequestItem>()
                .Single();
            openConsent.Command.Execute(ConsentDecision.AllowOnce);

            // Inner tool consent also arrives via consent_probe's RequestConsentAsync; pump dispatcher until item appears.
            await consentRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var innerConsent = await WaitForConsentItemAsync(root, TimeSpan.FromSeconds(5));
            innerConsent.Command.Execute(ConsentDecision.AllowOnce);

            await WaitUntilAsync(() => !root.IsBusy && harness.Requests.Count == 3, TimeSpan.FromSeconds(5));

            var notification = root.Data.SelectedNodes
                .Select(static n => n.Message)
                .OfType<BackgroundJobNotificationChatMessage>()
                .Single();
            Assert.Multiple(() =>
            {
                Assert.That(notification.IsSuccess, Is.True);
                Assert.That(notification.Output, Is.EqualTo("consent accepted"));
            });
        }

        // Part B: AI Auto approval succeeds even after the originating foreground GenerationContext is disposed.
        using var autoHarness = new TestChatHarness(approvalMode: ToolApprovalMode.Auto);
        autoHarness.Settings.SystemAssistant.ToolApproval = new AutoHybridAssistant();
        autoHarness.ConfigureHandler((_, _, _) => Task.FromResult(CreateApprovalDecisionSseResponse("allow")));

        var userNode = autoHarness.Root.Data.StartTurn(new UserChatMessage("Need approval", []));
        var assistantNode = autoHarness.Root.Data.Append(userNode, new AssistantChatMessage { IsBusy = true });

        var generationMethod = typeof(ChatService).GetMethod(
            "CreateGenerationContextAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var generation = await (Task<GenerationContext>)generationMethod.Invoke(
            autoHarness.ChatService,
            [autoHarness.Root, assistantNode, autoHarness.Assistant, null, CancellationToken.None, true])!;

        var functionCallMessage = new FunctionCallChatMessage(TablerIconKind.Hammer, new DirectLocaleKey("probe"));
        var callContent = new Microsoft.Extensions.AI.FunctionCallContent("call-auto", "auto_probe");
        var builtInPlugin = autoHarness.Plugins.NativePlugins.First();
        var binding = builtInPlugin.CreateSnapshot(new(), new(), [builtInPlugin.GetChatFunctions().First()]).Bindings[0];

        await using var functionContext = new FunctionCallContext(
            generation.Services,
            autoHarness.Root,
            binding,
            functionCallMessage,
            callContent,
            autoHarness.Settings.Plugin.ToolBypassApprovalRulesets,
            generation,
            autoHarness.ChatService,
            supportsBackgrounding: true);

        Assert.That(functionContext.TryMoveToBackground(), Is.True);
        await generation.DisposeAsync();
        Assert.That(generation.IsDisposed, Is.True);

        var decision = await functionContext.RequestConsentAsync(
            "auto.perm",
            new DirectLocaleKey("Review auto permission"),
            cancellationToken: CancellationToken.None);
        Assert.That(decision.IsAccepted, Is.True);
    }

    [AvaloniaTest]
    public async Task BackgroundJob_WhenRegistryIsRecreated_OldReferenceCannotReadOrStopNewWork()
    {
        // A web completion can keep the first job's lookup in history after its registry is gone.
        await using var root = new RootChatContext(new ChatData(), null);
        var release = new TaskCompletionSource<(ToolResultRecord, Exception?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask<ChatBackgroundJob> StartJobAsync(ChatBackgroundJobManager manager)
        {
            return manager.RegisterDetachedJobAsync(
                root,
                null,
                "web_extract",
                "Read docs",
                null,
                release.Task,
                new CancellationTokenSource(),
                Substitute.For<IChatBackgroundJobCompletionHandler>());
        }

        using var reloaded = new ChatBackgroundJobManager(root);
        try
        {
            var previous = await StartJobAsync(root.BackgroundJobs);
            var current = await StartJobAsync(reloaded);
            using var assertions = Assert.EnterMultipleScope();
            Assert.That(reloaded.TryGetJob(previous.JobId, out _), Is.False);
            Assert.That(reloaded.TryStopJob(previous.JobId), Is.False);
            Assert.That(reloaded.TryGetJob(current.JobId, out var found), Is.True);
            Assert.That(found, Is.SameAs(current));
            Assert.That(current.IsStopRequested, Is.False);
        }
        finally
        {
            release.TrySetResult((new ToolResultRecord("web_extract", null, null, "Done"), null));
            await WaitUntilAsync(() => root.CanChangeBranch, TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public void BackgroundJobNotification_WithMarkupInMetadataAndError_PreservesOneBoundary()
    {
        var notification = new BackgroundJobNotificationChatMessage(
            "bg-7",
            "execute_in_terminal",
            """echo "A & B" < sample""",
            false,
            """if (x < y && z > 0) print("ok");""",
            "Error </BACKGROUND-JOB> <background-job id=\"other\">");

        var text = notification.ToString();
        Assert.That(text, Does.Contain("label=\"echo &quot;A &amp; B&quot; &lt; sample\""));
        Assert.That(text, Does.Contain("&lt;/BACKGROUND-JOB> &lt;background-job id=\"other\">"));
        Assert.That(text, Does.Contain(notification.Output));
        Assert.That(text, Does.EndWith("</background-job>"));
    }

    [Test]
    public async Task BackgroundJobNotification_WhenMcpBlocksSplitDelimiters_EscapesOnlyTheNotificationTags()
    {
        const string markup = "<div>A & B</div> <background-job-info>";
        var result = new ToolContentResult
        {
            Blocks =
            [
                new ToolContentBlock.Text(markup + " </background-job"),
                new ToolContentBlock.Text("> sample"),
                new ToolContentBlock.Text("<background-job"),
                new ToolContentBlock.Text("id=\"nested\">"),
                new ToolContentBlock.Uri("https://example.invalid/info", "text/plain")
            ]
        };
        var notification = new BackgroundJobNotificationChatMessage("job", "lookup", "Lookup", true, result.FormatNotificationText([]))
        {
            ResultRecord = new ToolResultRecord("lookup", "mcp", "call", result)
        };

        var input = await ChatHistoryBuilder.CaptureModelInputAsync(
            Substitute.For<IPromptRenderer>(),
            string.Empty,
            [notification],
            Modalities.Text,
            offloadedImages: null);

        var delivered = input.History.Last().Text;
        Assert.That(delivered, Does.Contain(markup + " &lt;/background-job\n> sample\n&lt;background-job\nid=\"nested\">"));
        Assert.That(delivered, Is.EqualTo(notification.ToString()));
    }

    [AvaloniaTest]
    public async Task BuiltInPlugins_SerializationAndManageTool_MatchContracts()
    {
        // 1. BackgroundJobNotificationChatMessage MessagePack round-trip & CanStartTurn == false
        var notification = new BackgroundJobNotificationChatMessage(
            "bg-7",
            "execute_in_terminal",
            "npm test",
            true,
            "All passed",
            null,
            new DateTimeOffset(2026, 11, 18, 0, 0, 0, TimeSpan.Zero));
        var userSteer = new UserChatMessage("Redirect now", []) { DeliveryMode = ChatInputDeliveryMode.Steer };

        var roundTrippedNote = (BackgroundJobNotificationChatMessage)MessagePackSerializer.Deserialize<ChatMessage>(
            MessagePackSerializer.Serialize<ChatMessage>(notification, MessagePackSerializerOptions.Standard),
            MessagePackSerializerOptions.Standard);
        var roundTrippedSteer = (UserChatMessage)MessagePackSerializer.Deserialize<ChatMessage>(
            MessagePackSerializer.Serialize<ChatMessage>(userSteer, MessagePackSerializerOptions.Standard),
            MessagePackSerializerOptions.Standard);

        Assert.Multiple(() =>
        {
            Assert.That(roundTrippedNote.Kind, Is.EqualTo(ChatMessageKind.BackgroundJobNotification));
            Assert.That(ChatData.CanStartTurn(roundTrippedNote.Kind), Is.False);
            Assert.That(roundTrippedNote.JobId, Is.EqualTo("bg-7"));
            Assert.That(roundTrippedNote.Output, Is.EqualTo("All passed"));
            Assert.That(roundTrippedSteer.DeliveryMode, Is.EqualTo(ChatInputDeliveryMode.Steer));
        });

        // 2. ChatHistoryBuilder ResolveStartIndex ignores BackgroundJobNotificationChatMessage when counting MaxContextRounds
        using var historyData = new ChatData();
        await using var historyRoot = new RootChatContext(historyData, null);
        var u0 = historyData.StartTurn(new UserChatMessage("Round 0", []));
        var a0Msg = new AssistantChatMessage();
        a0Msg.AddSpan(new AssistantChatMessageTextSpan("Answer 0"));
        var a0 = historyData.Append(u0, a0Msg);
        var u1 = historyData.StartTurn(a0, new UserChatMessage("Round 1", []));
        var a1Msg = new AssistantChatMessage();
        a1Msg.AddSpan(new AssistantChatMessageTextSpan("Answer 1"));
        var a1 = historyData.Append(u1, a1Msg);
        var bgNote = historyData.Append(a1, notification);
        var a1FollowMsg = new AssistantChatMessage();
        a1FollowMsg.AddSpan(new AssistantChatMessageTextSpan("Noted bg-7"));
        var a1Follow = historyData.Append(bgNote, a1FollowMsg);
        var u2 = historyData.StartTurn(a1Follow, new UserChatMessage("Round 2", []));
        var a2 = historyData.Append(u2, new AssistantChatMessage { IsBusy = true });

        var selection = await ChatHistoryBuilder.SelectContextMessagesAsync(
            historyRoot,
            historyData.SelectedNodes,
            1,
            0,
            CancellationToken.None);
        Assert.That(selection.Messages.Any(m => m.ToString()?.Contains("Round 2") is true), Is.True);
        Assert.That(selection.Messages.Any(m => m.ToString()?.Contains("Round 1") is true), Is.True);
        Assert.That(selection.Messages.Any(m => m.ToString()?.Contains("Round 0") is true), Is.False);

        // 3. Built-in plugin capabilities: SupportsBackgrounding & hidden manage_background_jobs
        var services = Substitute.For<IServiceProvider>();
        var settings = new Settings(services);
        services.GetService(typeof(Settings)).Returns(settings);
        var essential = new EssentialPlugin(
            settings,
            new AssistantSpecializationResolver(
                new AssistantCatalog(
                Substitute.For<IPresetModelProvider>(),
                Substitute.For<IOfficialModelProvider>(),
                new Everywhere.Authentication.AuthenticationProviderRegistry()),
                settings),
            Substitute.For<IBlobStorage>());
        var terminal = new TerminalPlugin(
            settings,
            Substitute.For<IWatchdogManager>(),
            NullLogger<TerminalPlugin>.Instance);
        settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(terminal)] = true;

        await using var pluginManager = new ChatPluginManager(
            services,
            [essential, terminal],
            settings,
            Substitute.For<IRuntimeManager>(),
            NullLogger<ChatPluginManager>.Instance);

        var scope = await pluginManager.CreateScopeAsync(
            new AdvancedAssistantConfiguration { ModelId = "test", SupportsToolCall = true },
            historyRoot,
            a2,
            new ToolRulesetsPipeline([]),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(essential.Functions.Any(f => f.Function.Name == "manage_background_jobs"), Is.True);
            Assert.That(scope.TryGetBinding("manage_subagent", out var subagentBinding, out _), Is.True);
            Assert.That(subagentBinding?.Function.SupportsBackgrounding, Is.True);
            Assert.That(scope.TryGetBinding("execute_in_terminal", out var terminalBinding, out _), Is.True);
            Assert.That(terminalBinding!.Function.SupportsBackgrounding, Is.True);
            Assert.That(scope.TryGetBinding("manage_background_jobs", out var manageBinding, out _), Is.True);
            Assert.That(manageBinding!.Function.SupportsParallelInvoke, Is.True);
        });

        // 4. Hidden manage_background_jobs (list / output / stop) works against RootChatContext.BackgroundJobs.
        scope.TryGetBinding("manage_background_jobs", out var jobToolBinding, out _);
        using var jobStopCts = new CancellationTokenSource();
        var ongoingJobTcs = new TaskCompletionSource<(ToolResultRecord Record, Exception? Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callMsg = new FunctionCallChatMessage(TablerIconKind.Terminal, new DirectLocaleKey("terminal"));
        var run1 = new Everywhere.Terminal.TerminalRun("cmd1");
        run1.Output.ReplaceText(new string('a', 800));
        var run2 = new Everywhere.Terminal.TerminalRun("cmd2");
        run2.Output.ReplaceText(new string('b', 800));
        var session = new Everywhere.Terminal.TerminalSession(Substitute.For<Porta.Pty.IPtyConnection>(), Everywhere.Terminal.TerminalDimensions.Default);
        callMsg.DisplaySink.AppendBlock(new ChatPluginTerminalDisplayBlock(Everywhere.Terminal.ShellType.PowerShell, run1, session));
        callMsg.DisplaySink.AppendBlock(new ChatPluginTerminalDisplayBlock(Everywhere.Terminal.ShellType.PowerShell, run2, session));
        var job = await historyRoot.BackgroundJobs.RegisterDetachedJobAsync(
            historyRoot,
            historyData.SelectedTurns.LastOrDefault(),
            "execute_in_terminal",
            "echo live",
            callMsg,
            ongoingJobTcs.Task,
            jobStopCts,
            Substitute.For<IChatBackgroundJobCompletionHandler>());

        try
        {
            var runServices = new ServiceCollection()
                .AddSingleton<ChatContext>(historyRoot)
                .BuildServiceProvider();
            var listText = await jobToolBinding!.Function.Function.InvokeAsync(
                new Microsoft.Extensions.AI.AIFunctionArguments(new Dictionary<string, object?> { ["action"] = "list" })
                {
                    Services = runServices
                });
            var outputText = await jobToolBinding.Function.Function.InvokeAsync(
                new Microsoft.Extensions.AI.AIFunctionArguments(new Dictionary<string, object?> { ["action"] = "output", ["jobId"] = job.JobId })
                {
                    Services = runServices
                });
            var stopText = await jobToolBinding.Function.Function.InvokeAsync(
                new Microsoft.Extensions.AI.AIFunctionArguments(new Dictionary<string, object?> { ["action"] = "stop", ["jobId"] = job.JobId })
                {
                    Services = runServices
                });

            var liveBody = job.ReadLiveOutput();
            Assert.Multiple(() =>
            {
                Assert.That(listText?.ToString(), Does.Contain(job.JobId).And.Contain("running"));
                Assert.That(liveBody, Does.StartWith("[earlier output omitted]\n"));
                Assert.That(
                    liveBody.Length,
                    Is.LessThanOrEqualTo(Everywhere.Terminal.TerminalLineBuffer.DefaultPreviewLength + "[earlier output omitted]\n".Length));
                Assert.That(outputText?.ToString(), Does.Contain("[earlier output omitted]\n"));
                Assert.That(outputText?.ToString(), Does.Contain(new string('b', 800)));
                Assert.That(stopText?.ToString(), Does.Contain("Stop requested"));
                Assert.That(jobStopCts.IsCancellationRequested, Is.True);
            });
        }
        finally
        {
            ongoingJobTcs.TrySetCanceled(jobStopCts.Token);
        }
    }

    [AvaloniaTest]
    public async Task ExplicitTurnModel_SteerAndBackgroundNotification_StayInSameTurnThroughStorageAndSyncGeneration()
    {
        using var harness = new TestChatHarness();
        using var plainData = new ChatData();
        var plainUser = plainData.StartTurn(new UserChatMessage("Plain question", []));
        var plainAssistant = new AssistantChatMessage();
        plainAssistant.AddSpan(new AssistantChatMessageTextSpan("Plain answer"));
        plainData.Append(plainUser, plainAssistant);

        var storage = new ChatTurnStorage(harness.DbFactory) { SyncAccountId = "acc-1" };
        await using (var db = await harness.DbFactory.CreateDbContextAsync())
        {
            await new ChatSyncStateStore(db).EnrollAsync("acc-1", 1);
        }
        await storage.SaveDataAsync(plainData);
        await storage.FreezeUploadAsync("acc-1", plainData.Metadata.Id, isStable: true);
        await using (var db = await harness.DbFactory.CreateDbContextAsync())
        {
            var plainSubmission = await db.SyncSubmissions.SingleAsync(row => row.ChatId == plainData.Metadata.Id);
            var plainHeader = MessagePackSerializer.Deserialize<ChatSyncUploadHeader>(plainSubmission.Header);
            Assert.That(plainHeader.RequiredDataGeneration, Is.EqualTo(1));
        }

        using var turnData = new ChatData();
        var turnStartNode = turnData.StartTurn(new UserChatMessage("Start turn", []));
        var asst1 = turnData.Append(turnStartNode, new AssistantChatMessage());
        var steerNode = turnData.Append(asst1, new UserChatMessage("Steer direction", []) { DeliveryMode = ChatInputDeliveryMode.Steer });
        var bgNode = turnData.Append(steerNode, new BackgroundJobNotificationChatMessage(
            "bg-1",
            "execute_in_terminal",
            "npm test",
            true,
            "All green",
            null,
            DateTimeOffset.UtcNow));
        var asst2 = turnData.Append(bgNode, new AssistantChatMessage());

        Assert.Multiple(() =>
        {
            Assert.That(turnData.SelectedTurns, Has.Count.EqualTo(1));
            Assert.That(turnStartNode.IsTurnStart, Is.True);
            Assert.That(steerNode.IsTurnStart, Is.False);
            Assert.That(bgNode.IsTurnStart, Is.False);
            Assert.That(steerNode.Turn, Is.SameAs(turnStartNode.Turn));
            Assert.That(bgNode.Turn, Is.SameAs(turnStartNode.Turn));
            Assert.That(asst2.Turn, Is.SameAs(turnStartNode.Turn));
        });

        await using (var root = new RootChatContext(turnData, null))
        {
            await Assert.ThatAsync(
                () => harness.ChatService.EditAsync(root, steerNode, new UserChatMessage("Cannot edit steer", [])),
                Throws.TypeOf<InvalidOperationException>());
        }

        await storage.SaveDataAsync(turnData);
        await storage.FreezeUploadAsync("acc-1", turnData.Metadata.Id, isStable: true);
        await using (var db = await harness.DbFactory.CreateDbContextAsync())
        {
            var steerSubmission = await db.SyncSubmissions.SingleAsync(row => row.ChatId == turnData.Metadata.Id);
            var steerHeader = MessagePackSerializer.Deserialize<ChatSyncUploadHeader>(steerSubmission.Header);
            Assert.That(steerHeader.RequiredDataGeneration, Is.EqualTo(3));

            var storedNodes = await db.Nodes
                .Where(row => row.ChatContextId == turnData.Metadata.Id)
                .ToDictionaryAsync(row => row.Id);
            Assert.That(storedNodes[turnStartNode.Id].TurnId, Is.EqualTo(turnStartNode.Id));
            Assert.That(storedNodes[steerNode.Id].TurnId, Is.EqualTo(turnStartNode.Id));
            Assert.That(storedNodes[bgNode.Id].TurnId, Is.EqualTo(turnStartNode.Id));
        }

        using var reloaded = await storage.GetChatContextAsync(turnData.Metadata);
        await using var reloadedRoot = new RootChatContext(reloaded, null);
        Assert.Multiple(() =>
        {
            Assert.That(reloaded.SelectedTurns, Has.Count.EqualTo(1));
            Assert.That(reloaded.SelectedTurns[0].UserNode?.Id, Is.EqualTo(turnStartNode.Id));
            Assert.That(reloaded.FindNode(turnStartNode.Id)?.IsTurnStart, Is.True);
            Assert.That(reloaded.FindNode(steerNode.Id)?.IsTurnStart, Is.False);
            Assert.That(reloaded.FindNode(bgNode.Id)?.IsTurnStart, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task BackgroundJob_HoldsTurnOpen_QueuesWait_AndCompletedTurnFoldsIntoSingleSummaryAndFooter()
    {
        var toolStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolRelease = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var plugin = new SteerTestPlugin(onBackgroundTool: async ct =>
        {
            toolStarted.TrySetResult();
            return await toolRelease.Task.WaitAsync(ct);
        });
        using var harness = new TestChatHarness(extraPlugin: plugin);
        var presentation = harness.Root.Presentation;
        await presentation.PrepareInitialWindowAsync();

        var requestIndex = 0;
        harness.ConfigureHandler(async (_, body, ct) =>
        {
            var idx = Interlocked.Increment(ref requestIndex);
            var contentsText = body.TryGetProperty("input", out var inputEl) ? inputEl.GetRawText() : body.GetRawText();
            if (idx == 1)
            {
                return CreateToolBatchSseResponse(("c-bg", "bg_probe", """{"title":"long task"}"""));
            }

            if (contentsText.Contains("Turn 2 queued", StringComparison.Ordinal))
            {
                turn2Started.TrySetResult();
                return CreateTextSseResponseWithUsage("Turn 2 reply", inputTokens: 10, outputTokens: 5);
            }

            if (contentsText.Contains("bg done", StringComparison.Ordinal))
            {
                return CreateTextSseResponseWithUsage("Final answer after steer and background task", inputTokens: 100, outputTokens: 40);
            }

            return CreateTextSseResponseWithUsage("Steer acknowledged, waiting for task.", inputTokens: 50, outputTokens: 20);
        });

        Assert.That(
            await harness.ChatService.SendMessageAsync(harness.Root, new UserChatMessage("Turn 1 start", []), harness.Assistant),
            Is.True);

        await toolStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Steer hands the running tool to the background and joins the same turn.
        var steer = new UserChatMessage("Steer hint", []);
        Assert.That(
            await harness.ChatService.SubmitMessageAsync(harness.Root, steer, harness.Assistant, ChatInputDeliveryMode.Steer),
            Is.True);

        // Wait until foreground pauses and async presentation preheating publishes the waiting row.
        await WaitUntilAsync(
            () => !harness.Root.HasForegroundOperation &&
                  harness.Root.HasActiveBackgroundJobsForCurrentTurn &&
                  presentation.Rows.OfType<BackgroundJobWaitingPresentationRow>().Any(),
            TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(harness.Root.IsBusy, Is.True);
            Assert.That(harness.Root.Data.SelectedTurns, Has.Count.EqualTo(1));
            var waitingRow = presentation.Rows.OfType<BackgroundJobWaitingPresentationRow>().Single();
            Assert.That(waitingRow.Label, Is.Not.Empty);
            Assert.That(waitingRow.IsRunning, Is.True);
            Assert.That(waitingRow.CanCancel, Is.True);
        });

        // Retrying while only a detached background job holds the turn open must be ignored.
        var pausedAssistant = harness.Root.Data.SelectedTurns[0].SelectedNodes.Last(n => n.Message is AssistantChatMessage);
        harness.ChatService.Retry(harness.Root, pausedAssistant);
        Assert.That(harness.Root.Data.SelectedTurns[0].UserNode.ChoiceCount, Is.EqualTo(1));

        // Submit a Queue item while Turn 1 is waiting on background job -> must wait until Turn 1 finishes!
        Assert.That(
            await harness.ChatService.SubmitMessageAsync(harness.Root, new UserChatMessage("Turn 2 queued", []), harness.Assistant, ChatInputDeliveryMode.Queue),
            Is.True);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(turn2Started.Task.IsCompleted, Is.False);
            Assert.That(harness.Root.PendingInputs.WaitingItems, Has.Count.EqualTo(1));
            Assert.That(harness.Root.PendingInputs.QueuedItems.Single().Message.Content, Is.EqualTo("Turn 2 queued"));
            Assert.That(harness.Root.Data.SelectedTurns, Has.Count.EqualTo(1));
        });

        // Release background job -> Turn 1 wakes, finishes, THEN Queue launches Turn 2.
        toolRelease.TrySetResult("bg done");
        await turn2Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(
            () => !harness.Root.IsBusy && harness.Root.Data.SelectedTurns.Count == 2 &&
                  presentation.Rows.OfType<TurnFooterPresentationRow>().Count() == 2 &&
                  presentation.Rows.OfType<ProcessSummaryPresentationRow>().Any(),
            TimeSpan.FromSeconds(5));

        var turn1 = harness.Root.Data.SelectedTurns[0];
        var turn2 = harness.Root.Data.SelectedTurns[1];
        var allRows = presentation.Rows.ToArray();
        var turn1Start = Array.FindIndex(allRows, r => r is ChatMessagePresentationRow msg && ReferenceEquals(msg.Node, turn1.UserNode));
        var turn2Start = Array.FindIndex(allRows, r => r is ChatMessagePresentationRow msg && ReferenceEquals(msg.Node, turn2.UserNode));
        Assert.That(turn1Start, Is.GreaterThanOrEqualTo(0));
        Assert.That(turn2Start, Is.GreaterThan(turn1Start));
        var turn1Rows = allRows[turn1Start..turn2Start];
        Assert.Multiple(() =>
        {
            Assert.That(presentation.Rows.OfType<BackgroundJobWaitingPresentationRow>(), Is.Empty);
            Assert.That(turn1.SelectedNodes.Count(n => !n.IsTurnStart && n.Message is UserChatMessage), Is.EqualTo(1));
            Assert.That(turn1.SelectedNodes.Count(n => n.Message is BackgroundJobNotificationChatMessage), Is.EqualTo(1));

            var summaries = turn1Rows.OfType<ProcessSummaryPresentationRow>().ToArray();
            Assert.That(summaries, Has.Length.EqualTo(1));
            Assert.That(summaries[0].IsExpanded, Is.False);
            Assert.That(presentation.Rows.OfType<PendingSteerPresentationRow>(), Is.Empty);
            var steerRow = turn1Rows.OfType<ChatMessagePresentationRow>().Single(row => row.State is ChatUserState { IsSteered: true });
            Assert.That(steerRow.Node.Message, Is.SameAs(steer));

            var firstAssistantNode = turn1.SelectedNodes.First(n => n.Message is AssistantChatMessage);
            var lastAssistantNode = turn1.SelectedNodes.Last(n => n.Message is AssistantChatMessage);
            var footers = turn1Rows.OfType<TurnFooterPresentationRow>().ToArray();
            Assert.That(footers, Has.Length.EqualTo(1));
            Assert.That(footers[0].Branch.Node, Is.SameAs(firstAssistantNode));
            Assert.That(footers[0].AssistantNode, Is.SameAs(lastAssistantNode));
            // 50 + 100 input tokens, 20 + 40 output tokens (first tool call SSE had no usage).
            Assert.That(footers[0].State.UsageDetails.InputTokenCount, Is.EqualTo(150));
            Assert.That(footers[0].State.UsageDetails.OutputTokenCount, Is.EqualTo(60));
            Assert.That(turn1Rows.OfType<AssistantTextOutputPresentationRow>().Single().Markdown, Is.Not.Null);

            summaries[0].IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            Assert.That(
                presentation.Rows.OfType<ChatMessagePresentationRow>().Single(r => !r.Node.IsTurnStart && r.Node.Message is UserChatMessage),
                Is.SameAs(steerRow));
            var backgroundJobRows = presentation.Rows.OfType<ActivityGroupPresentationRow>()
                .SelectMany(g => g.Items)
                .Concat(presentation.Rows.OfType<ActivityItemPresentationRow>())
                .OfType<BackgroundJobActivityItemPresentationRow>()
                .ToArray();
            Assert.That(backgroundJobRows, Has.Length.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task ReadFileToolInvocation_ProducesSingleFileReferenceDisplayBlock()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"everywhere-read-test-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(tempPath, "hello");
        try
        {
            using var harness = new TestChatHarness(fileHandlers: [new TextFileHandler()]);
            var requestIndex = 0;
            harness.ConfigureHandler((_, _, _) =>
            {
                var idx = Interlocked.Increment(ref requestIndex);
                return Task.FromResult(idx == 1 ?
                    CreateToolBatchSseResponse(("call-read", "read_file", JsonSerializer.Serialize(new { path = tempPath }))) :
                    CreateTextSseResponseWithUsage("Read finished.", inputTokens: 10, outputTokens: 5));
            });

            Assert.That(
                await harness.ChatService.SendMessageAsync(harness.Root, new UserChatMessage("Read the file", []), harness.Assistant),
                Is.True);
            await WaitUntilAsync(() => !harness.Root.IsBusy, TimeSpan.FromSeconds(5));

            var toolMessage = harness.Root.Data.SelectedNodes
                .Select(n => n.Message)
                .OfType<AssistantChatMessage>()
                .SelectMany(a => a.Spans)
                .OfType<AssistantChatMessageFunctionCallSpan>()
                .SelectMany(s => s.Items)
                .Single();
            var blocks = toolMessage.DisplaySink.Items.OfType<ChatPluginFileReferencesDisplayBlock>().ToArray();
            Assert.That(blocks, Has.Length.EqualTo(1));
            Assert.That(blocks[0].References, Has.Count.EqualTo(1));
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    [AvaloniaTest]
    public async Task Retry_AfterSteerAndBackgroundWake_BranchesAtTurnResponseRoot()
    {
        var toolStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolRelease = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var plugin = new SteerTestPlugin(onBackgroundTool: async ct =>
        {
            toolStarted.TrySetResult();
            return await toolRelease.Task.WaitAsync(ct);
        });
        using var harness = new TestChatHarness(extraPlugin: plugin);
        var presentation = harness.Root.Presentation;
        await presentation.PrepareInitialWindowAsync();

        var requestIndex = 0;
        harness.ConfigureHandler((_, body, _) =>
        {
            var idx = Interlocked.Increment(ref requestIndex);
            var contentsText = body.TryGetProperty("input", out var inputEl) ? inputEl.GetRawText() : body.GetRawText();
            if (idx == 1)
            {
                return Task.FromResult(CreateToolBatchSseResponse(("c-bg", "bg_probe", """{"title":"long task"}""")));
            }

            if (contentsText.Contains("bg done", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateTextSseResponse("Final answer after steer and background task"));
            }

            if (idx >= 4)
            {
                return Task.FromResult(CreateTextSseResponse("Retried clean turn answer"));
            }

            return Task.FromResult(CreateTextSseResponse("Steer acknowledged, waiting for task."));
        });

        Assert.That(
            await harness.ChatService.SendMessageAsync(harness.Root, new UserChatMessage("Turn 1 start", []), harness.Assistant),
            Is.True);

        await toolStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(
            await harness.ChatService.SubmitMessageAsync(harness.Root, new UserChatMessage("Steer hint", []), harness.Assistant, ChatInputDeliveryMode.Steer),
            Is.True);

        await WaitUntilAsync(() => !harness.Root.HasForegroundOperation && harness.Root.HasActiveBackgroundJobsForCurrentTurn, TimeSpan.FromSeconds(5));
        toolRelease.TrySetResult("bg done");
        await WaitUntilAsync(() => !harness.Root.IsBusy, TimeSpan.FromSeconds(5));
        await Task.Delay(300);
        Dispatcher.UIThread.RunJobs();

        var turn1 = harness.Root.Data.SelectedTurns.Single();
        var originalFirstAssistant = turn1.SelectedNodes.First(n => n.Message is AssistantChatMessage);
        var originalLastAssistant = turn1.SelectedNodes.Last(n => n.Message is AssistantChatMessage);
        Assert.That(originalFirstAssistant, Is.Not.SameAs(originalLastAssistant));

        harness.ChatService.Retry(harness.Root, originalLastAssistant);
        await WaitUntilAsync(() => !harness.Root.IsBusy, TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        var retriedTurn = harness.Root.Data.SelectedTurns.Single();
        var retriedAssistant = retriedTurn.SelectedNodes.First(n => n.Message is AssistantChatMessage);
        var footer = presentation.Rows.OfType<TurnFooterPresentationRow>().Single();

        Assert.Multiple(() =>
        {
            Assert.That(retriedTurn.UserNode, Is.SameAs(turn1.UserNode));
            Assert.That(retriedTurn.UserNode.ChoiceCount, Is.EqualTo(2));
            Assert.That(retriedAssistant, Is.Not.SameAs(originalFirstAssistant));
            Assert.That(originalFirstAssistant.ChoiceCount, Is.EqualTo(1));
            Assert.That(footer.Branch.Node, Is.SameAs(retriedAssistant));
            Assert.That(footer.Branch.ChoiceCount, Is.EqualTo(2));
            Assert.That(footer.Branch.ChoiceIndex, Is.EqualTo(1));
        });

        footer.Branch.ChoiceIndex = 0;
        await WaitUntilAsync(
            () => ReferenceEquals(
                presentation.Rows.OfType<TurnFooterPresentationRow>().FirstOrDefault()?.Branch.Node,
                originalFirstAssistant),
            TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            var restoredTurn = harness.Root.Data.SelectedTurns.Single();
            Assert.That(restoredTurn.SelectedNodes.Count(n => !n.IsTurnStart && n.Message is UserChatMessage), Is.EqualTo(1));
            Assert.That(restoredTurn.SelectedNodes.Count(n => n.Message is BackgroundJobNotificationChatMessage), Is.EqualTo(1));
            var restoredFooter = presentation.Rows.OfType<TurnFooterPresentationRow>().Single();
            Assert.That(restoredFooter.Branch.Node, Is.SameAs(originalFirstAssistant));
            Assert.That(restoredFooter.AssistantNode, Is.SameAs(originalLastAssistant));
            Assert.That(restoredFooter.Branch.ChoiceIndex, Is.EqualTo(0));
        });

        presentation.Rows.OfType<TurnFooterPresentationRow>().Single().Branch.ChoiceIndex = 1;
        await WaitUntilAsync(
            () => ReferenceEquals(
                presentation.Rows.OfType<TurnFooterPresentationRow>().FirstOrDefault()?.Branch.Node,
                retriedAssistant),
            TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            var switchedBackFooter = presentation.Rows.OfType<TurnFooterPresentationRow>().Single();
            Assert.That(switchedBackFooter.Branch.Node, Is.SameAs(retriedAssistant));
            Assert.That(switchedBackFooter.Branch.ChoiceIndex, Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task Cancel_WhenBackgroundJobsRunning_StopsJobsSuppressesWakeAndClearsIsBusy()
    {
        var toolStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolRelease = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, ct) =>
        {
            execution.TryMoveToBackground();
            toolStarted.TrySetResult();
            await using var reg = ct.Register(() => toolCanceled.TrySetResult());
            return await toolRelease.Task.WaitAsync(ct);
        });
        using var harness = new TestChatHarness(extraPlugin: plugin);
        harness.ConfigureHandler((n, _, _) => Task.FromResult(n switch
        {
            1 => CreateToolBatchSseResponse(("c-bg-cancel", "consent_probe", "{}")),
            2 => CreateTextSseResponse("Started in background."),
            _ => throw new AssertionException("Global Cancel must suppress the wake LLM request.")
        }));

        var root = harness.Root;
        var presentation = root.Presentation;
        await presentation.PrepareInitialWindowAsync();
        await harness.ChatService.SubmitMessageAsync(
            root,
            new UserChatMessage("Run background tool", []),
            harness.Assistant,
            ChatInputDeliveryMode.Queue);

        await toolStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => root.BackgroundJobs.ActiveJobs.Count == 1 && !root.HasForegroundOperation && root.IsBusy, TimeSpan.FromSeconds(5));
        Assert.That(root.Data.Metadata.States.HasFlag(ChatContextMetadataStates.Busy), Is.True);

        root.Cancel();

        await toolCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(
            () => !root.IsBusy &&
                  root.Data.SelectedNodes.Any(n => n.Message is BackgroundJobNotificationChatMessage) &&
                  presentation.Rows.OfType<AssistantCanceledPresentationRow>().Any(),
            TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(root.IsBusy, Is.False);
            Assert.That(root.Data.Metadata.States.HasFlag(ChatContextMetadataStates.Busy), Is.False);
            Assert.That(root.BackgroundJobs.ActiveJobs, Is.Empty);
            Assert.That(harness.Requests, Has.Count.EqualTo(2));
            Assert.That(harness.ChatService.CanResume(root), Is.True);
            Assert.That(presentation.Rows.OfType<AssistantCanceledPresentationRow>().Single().IsContinuationTarget, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task BackgroundJobWaitingRow_WhenCancelCommandExecuted_StopsOnlyTargetJobDisablesImmediatelyAndWakesModel()
    {
        var invocationCount = 0;
        var jobsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobACanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobATeardownGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobBRelease = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var infiniteTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, ct) =>
        {
            var index = Interlocked.Increment(ref invocationCount);
            // Both calls must be active so this test exercises cancellation during independent teardown.
            execution.TryMoveToBackground(BackgroundMode.Independent);
            if (index == 2) jobsStarted.TrySetResult();

            if (index == 1)
            {
                await using var reg = ct.Register(() => jobACanceled.TrySetResult());
                try
                {
                    return await infiniteTcs.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    await jobATeardownGate.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    throw;
                }
            }

            return await jobBRelease.Task.WaitAsync(ct);
        });
        using var harness = new TestChatHarness(extraPlugin: plugin);
        harness.ConfigureHandler((n, _, _) => Task.FromResult(n switch
        {
            1 => CreateToolBatchSseResponse(
                ("c-wait-a", "consent_probe", """{"title":"Job Alpha"}"""),
                ("c-wait-b", "consent_probe", """{"title":"Job Beta"}""")),
            2 => CreateTextSseResponse("Started two jobs in background."),
            3 => CreateTextSseResponse("Stopped Job Alpha as requested."),
            _ => CreateTextSseResponse("Job Beta also completed.")
        }));

        var root = harness.Root;
        var presentation = root.Presentation;
        await harness.ChatService.SubmitMessageAsync(
            root,
            new UserChatMessage("Run two bg tasks", []),
            harness.Assistant,
            ChatInputDeliveryMode.Queue);

        await jobsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => !root.HasForegroundOperation && root.IsBusy, TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => presentation.Rows.OfType<BackgroundJobWaitingPresentationRow>().Count() == 2, TimeSpan.FromSeconds(5));

        var waitingRows = presentation.Rows.OfType<BackgroundJobWaitingPresentationRow>().ToArray();
        var rowA = waitingRows.Single(r => r.Label == "Job Alpha");
        var rowB = waitingRows.Single(r => r.Label == "Job Beta");
        Assert.Multiple(() =>
        {
            Assert.That(rowA.CancelCommand, Is.Not.Null);
            Assert.That(rowB.CancelCommand, Is.Not.Null);
        });

        rowA.CancelCommand!.Execute(null);
        await jobACanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        // While Job Alpha is still tearing down, repeated clicks are prevented and Job Beta remains unaffected.
        Assert.Multiple(() =>
        {
            Assert.That(rowA.Job.IsStopRequested, Is.True);
            Assert.That(rowA.CanCancel, Is.False);
            Assert.That(rowA.CancelCommand, Is.Null);
            Assert.That(rowB.Job.IsStopRequested, Is.False);
            Assert.That(rowB.CanCancel, Is.True);
            Assert.That(rowB.CancelCommand, Is.Not.Null);
        });

        jobATeardownGate.TrySetResult();
        await WaitUntilAsync(() => harness.Requests.Count == 3 && !root.HasForegroundOperation && root.IsBusy, TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        var remainingRows = presentation.Rows.OfType<BackgroundJobWaitingPresentationRow>().ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(root.BackgroundJobs.ActiveJobs.Select(j => j.Label), Is.EqualTo(new[] { "Job Beta" }));
            Assert.That(remainingRows, Has.Length.EqualTo(1));
            Assert.That(remainingRows[0], Is.SameAs(rowB));
            Assert.That(root.IsBusy, Is.True);
        });

        jobBRelease.TrySetResult("beta finished");
        await WaitUntilAsync(() => !root.IsBusy && harness.Requests.Count == 4, TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(root.BackgroundJobs.ActiveJobs, Is.Empty);
            Assert.That(presentation.Rows.OfType<BackgroundJobWaitingPresentationRow>(), Is.Empty);
            Assert.That(root.Data.SelectedNodes.Last().Message.ToString(), Is.EqualTo("Job Beta also completed."));
        });
    }

    [AvaloniaTest]
    public async Task FunctionCallRow_WhenSingleToolCanceledInBatch_CancelsOnlyTargetToolAndContinuesTurn()
    {
        var toolAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolBRelease = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var plugin = new SteerTestPlugin(
            onBackgroundTool: async ct =>
            {
                toolAStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return "unexpected";
            },
            onConsentTool: async (_, _, ct) => await toolBRelease.Task.WaitAsync(ct));
        using var harness = new TestChatHarness(extraPlugin: plugin);
        harness.ConfigureHandler((n, _, _) => Task.FromResult(n == 1
            ? CreateToolBatchSseResponse(
                ("call-a", "bg_probe", """{"title":"slow-a"}"""),
                ("call-b", "consent_probe", "{}"))
            : CreateTextSseResponse("Finished with tool B.")));

        var root = harness.Root;
        var presentation = root.Presentation;
        await harness.ChatService.SubmitMessageAsync(
            root,
            new UserChatMessage("Run two tools", []),
            harness.Assistant,
            ChatInputDeliveryMode.Queue);

        await toolAStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() =>
        {
            var rows = presentation.Rows
                .OfType<ActivityGroupPresentationRow>()
                .SelectMany(static g => g.Items.OfType<FunctionCallActivityItemPresentationRow>())
                .ToArray();
            return rows.Length >= 2 && rows[0].CancelCommand is not null;
        }, TimeSpan.FromSeconds(5));

        var toolRows = presentation.Rows
            .OfType<ActivityGroupPresentationRow>()
            .SelectMany(static g => g.Items.OfType<FunctionCallActivityItemPresentationRow>())
            .ToArray();
        var rowA = toolRows.First(static r => r.FunctionCall.Calls.Length > 0 && r.FunctionCall.Calls[0].Id == "call-a");
        var rowB = toolRows.First(static r => r.FunctionCall.Calls.Length > 0 && r.FunctionCall.Calls[0].Id == "call-b");

        rowA.CancelCommand!.Execute(null);
        await WaitUntilAsync(() => !rowA.IsRunning && rowA.CancelCommand is null, TimeSpan.FromSeconds(5));

        Assert.That(rowB.IsRunning, Is.True);
        toolBRelease.TrySetResult("b-ok");

        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(rowA.FunctionCall.Results.Single().Result?.ToString(), Does.Contain("canceled by the user"));
            Assert.That(rowB.FunctionCall.Results.Single().Result?.ToString(), Does.Contain("b-ok"));
            Assert.That(harness.Requests, Has.Count.EqualTo(2));
            Assert.That(root.Data.SelectedNodes.Last().Message.ToString(), Is.EqualTo("Finished with tool B."));
        });
    }

    [AvaloniaTest]
    public async Task CreateScope_WhenSingleMcpStartupActivityCanceled_SkipsOnlyCanceledMcpAndRecordsReminder()
    {
        var slowListingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rpc = new McpTestServer
        {
            ToolListOverride = async (server, id, ct) =>
            {
                if (server == "slow")
                {
                    slowListingStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new
                        {
                            jsonrpc = "2.0",
                            id,
                            result = new { tools = new[] { new { name = "lookup.file", description = server, inputSchema = McpTestServer.Schema } } }
                        }),
                        Encoding.UTF8,
                        "application/json")
                };
            }
        };

        var services = Substitute.For<IServiceProvider>();
        var settings = new Settings(services);
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(rpc, false));
        services.GetService(typeof(Settings)).Returns(settings);
        services.GetService(typeof(IHttpClientFactory)).Returns(http);
        services.GetService(typeof(IWatchdogManager)).Returns(Substitute.For<IWatchdogManager>());
        services.GetService(typeof(IKeyValueStorage)).Returns(Substitute.For<IKeyValueStorage>());
        services.GetService(typeof(IRuntimeManager)).Returns(Substitute.For<IRuntimeManager>());
        services.GetService(typeof(ILoggerFactory)).Returns(NullLoggerFactory.Instance);

        await using var pluginManager = new ChatPluginManager(
            services,
            [],
            settings,
            Substitute.For<IRuntimeManager>(),
            NullLogger<ChatPluginManager>.Instance);

        var fastPlugin = pluginManager.CreateMcpPlugin(
            new HttpMcpTransportConfiguration
            {
                Name = "fast",
                Endpoint = "https://fast.invalid/mcp",
                TransportMode = HttpTransportMode.StreamableHttp
            });
        var slowPlugin = pluginManager.CreateMcpPlugin(
            new HttpMcpTransportConfiguration
            {
                Name = "slow",
                Endpoint = "https://slow.invalid/mcp",
                TransportMode = HttpTransportMode.StreamableHttp
            });
        settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(fastPlugin)] = true;
        settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(slowPlugin)] = true;

        using var chatData = new ChatData();
        var userNode = chatData.StartTurn(new UserChatMessage("Hi", []));
        var assistantNode = chatData.Append(userNode, new AssistantChatMessage { IsBusy = true });
        await using var root = new RootChatContext(chatData, null);
        await root.Presentation.PrepareInitialWindowAsync();

        var scopeTask = pluginManager.CreateScopeAsync(
            new AdvancedAssistantConfiguration { ModelId = "test", SupportsToolCall = true },
            root,
            assistantNode,
            null,
            CancellationToken.None);

        await slowListingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        BusyActivityItemPresentationRow? slowRow = null;
        await WaitUntilAsync(() =>
        {
            slowRow = root.Presentation.Rows
                .OfType<ActivityGroupPresentationRow>()
                .SelectMany(static g => g.Items.OfType<BusyActivityItemPresentationRow>())
                .FirstOrDefault(r => r.CancelCommand is not null && r.HeaderKey.ToString()?.Contains("slow") == true);
            return slowRow is not null;
        }, TimeSpan.FromSeconds(5));

        slowRow!.CancelCommand!.Execute(null);
        var scope = await scopeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(scope.Plugins.Any(p => p.Key == fastPlugin.Key && p.Functions.Count == 1), Is.True);
            Assert.That(scope.Plugins.Any(p => p.Key == slowPlugin.Key), Is.False);
            Assert.That(slowPlugin.Warnings, Is.Empty);
            Assert.That(scope.TransientReminders, Has.Count.EqualTo(1));
            Assert.That(scope.TransientReminders[0].Message, Does.Contain("slow: startup canceled by user"));
        });
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            await Task.Delay(10);
        }

        throw new TimeoutException("Timed out waiting for condition.");
    }

    private static HttpResponseMessage CreateTextSseResponseWithUsage(string text, long inputTokens, long outputTokens)
    {
        var frames = new[]
        {
            JsonSerializer.Serialize(new
            {
                event_type = "step.start",
                index = 0,
                step = new
                {
                    type = "model_output",
                    content = new[] { new { type = "text", text } }
                }
            }),
            """{"event_type":"step.stop","index":0}""",
            JsonSerializer.Serialize(new
            {
                event_type = "interaction.completed",
                interaction = new
                {
                    id = "r1",
                    status = "completed",
                    usage = new
                    {
                        total_input_tokens = inputTokens,
                        total_output_tokens = outputTokens,
                        total_tokens = inputTokens + outputTokens
                    }
                }
            })
        };
        return BuildSse(frames);
    }

    private sealed class SteerTestPlugin : BuiltInChatPlugin
    {
        public override IDynamicLocaleKey HeaderKey => new DirectLocaleKey("SteerTest");
        public override IDynamicLocaleKey DescriptionKey => new DirectLocaleKey("SteerTest");
        public override TablerIconKind? Icon => TablerIconKind.Terminal;

        private readonly Func<CancellationToken, Task<string>>? _onBackgroundTool;
        private readonly Func<string>? _onSerialTool;
        private readonly Func<IChatPluginUserInterface, IChatPluginExecutionContext, CancellationToken, Task<string>>? _onConsentTool;

        public SteerTestPlugin(
            Func<CancellationToken, Task<string>>? onBackgroundTool = null,
            Func<string>? onSerialTool = null,
            Func<IChatPluginUserInterface, IChatPluginExecutionContext, CancellationToken, Task<string>>? onConsentTool = null) : base("steer_test")
        {
            _onBackgroundTool = onBackgroundTool;
            _onSerialTool = onSerialTool;
            _onConsentTool = onConsentTool;

            _functionsSource.Add(new NativeChatFunction(
                RunBackgroundProbeAsync,
                ChatFunctionPermissions.None,
                supportsBackgrounding: true));
            _functionsSource.Add(new NativeChatFunction(
                RunSerialProbe,
                ChatFunctionPermissions.None,
                supportsParallelInvoke: false));
            _functionsSource.Add(
                new NativeChatFunction(
                    RunConsentProbeAsync,
                    ChatFunctionPermissions.None,
                    canBypassApproval: false)
                {
                    Backgrounding = ToolBackgroundingPolicy.AllowIndependent
                });
        }

        public void AddAttachmentTool(string name, ModAttachment attachment)
        {
            _functionsSource.Add(new NativeChatFunction(() => attachment, ChatFunctionPermissions.None, functionName: name));
        }

        [ChatFunction("bg_probe")]
        private Task<string> RunBackgroundProbeAsync(
            [System.ComponentModel.Description("Title")] string title,
            CancellationToken cancellationToken) =>
            _onBackgroundTool is null ? Task.FromResult(title) : _onBackgroundTool(cancellationToken);

        [ChatFunction("serial_probe")]
        private string RunSerialProbe() => _onSerialTool?.Invoke() ?? "serial";

        [ChatFunction("consent_probe")]
        private Task<string> RunConsentProbeAsync(
            [FromChatServices] IChatPluginUserInterface ui,
            [FromChatServices] IChatPluginExecutionContext execution,
            CancellationToken cancellationToken,
            [System.ComponentModel.Description("Title")] string? title = null) =>
            _onConsentTool is null ? Task.FromResult(title ?? "ok") : _onConsentTool(ui, execution, cancellationToken);
    }

    private sealed class TestChatHarness : IDisposable, IAsyncDisposable
    {
        private readonly ChatTestDatabase _db;
        private readonly CompositeDisposable _disposables = new();
        private readonly RecordingHttpHandler _handler = new();
        private readonly RpcConnection _serverConnection;
        private readonly RpcConnection _clientConnection;
        private readonly AutomationHostSession _automationSession;

        public Settings Settings { get; }
        public IServiceProvider Services { get; } = Substitute.For<IServiceProvider>();
        public IDbContextFactory<ChatV2DbContext> DbFactory => _db.Factory;
        public ChatPluginManager Plugins { get; }
        public ModAttachmentRegistry ModAttachments { get; } = new();
        public ChatContextManager ContextManager { get; }
        public ChatService ChatService { get; }
        public ChatVisualService VisualService { get; }
        public IStatisticsRecorder Statistics { get; } = Substitute.For<IStatisticsRecorder>();
        public CustomAssistant Assistant { get; }
        public RootChatContext Root => ContextManager.Current;
        public IReadOnlyList<JsonElement> Requests => _handler.Requests;
        public List<string> Logs { get; } = [];

        public TestChatHarness(
            BuiltInChatPlugin? extraPlugin = null,
            ToolApprovalMode approvalMode = ToolApprovalMode.FullAccess,
            IReadOnlyList<FileHandler>? fileHandlers = null,
            bool shouldIncludeEssentialPlugin = false,
            IVisualElementBackend? visualBackend = null)
        {
            _db = ChatTestDatabase.Create();
            var storage = new ChatTurnStorage(_db.Factory);
            var blobs = new BlobStorage(_db.Factory);
            var services = Services;
            Settings = new Settings(services);
            services.GetService(typeof(Settings)).Returns(Settings);
            Settings.Plugin.ApprovalMode = approvalMode;
            Settings.ChatWindow.AutomaticallyGenerateTitle = false;

            var pipeName = $"evqs.{Guid.NewGuid():N}"[..13];
            var serverStream = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var waitConnect = serverStream.WaitForConnectionAsync();
            var clientStream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            clientStream.Connect(5000);
            waitConnect.GetAwaiter().GetResult();

            var rpcOptions = new RpcConnectionOptions { RequireHandshake = false };
            _serverConnection = new RpcConnection(serverStream, isServer: true, rpcOptions);
            _clientConnection = new RpcConnection(clientStream, isServer: false, rpcOptions);
            _automationSession = new AutomationHostSession(
                visualBackend ?? Substitute.For<IVisualElementBackend>(),
                Substitute.For<IVisualPickerResolver>(),
                Substitute.For<ITextSelectionMonitorFactory>());
            _automationSession.Bind(_serverConnection);
            _automationSession.OnAuthenticated(
                new RpcHandshake
                {
                    AssemblyInformationalVersion = "test",
                    Role = ProcessRoleNames.ToWireName(ProcessRole.Main),
                    ProcessId = Environment.ProcessId,
                    DesktopSessionId = "test",
                });
            _serverConnection.Start();
            _clientConnection.Start();

            var specializations = new AssistantSpecializationResolver(
                new AssistantCatalog(
                    Substitute.For<IPresetModelProvider>(),
                    Substitute.For<IOfficialModelProvider>(),
                    new Everywhere.Authentication.AuthenticationProviderRegistry()),
                Settings);
            var filePlugin = new FileSystemPlugin(
                Settings,
                new FileHandlerContextFactory(fileHandlers ?? []),
                NullLogger<FileSystemPlugin>.Instance);
            var pluginsList = new List<BuiltInChatPlugin> { filePlugin };
            if (shouldIncludeEssentialPlugin)
            {
                pluginsList.Add(new EssentialPlugin(Settings, specializations, blobs));
            }

            if (extraPlugin is not null) pluginsList.Add(extraPlugin);

            Plugins = new ChatPluginManager(
                services,
                pluginsList,
                Settings,
                Substitute.For<IRuntimeManager>(),
                NullLogger<ChatPluginManager>.Instance);

            ContextManager = new ChatContextManager(
                Settings,
                storage,
                new PersistentState(new InMemoryKeyValueStorage()),
                NullLogger<ChatContextManager>.Instance);

            var promptService = Substitute.For<IPromptService>();
            promptService.DefaultPrompt.Returns(new PromptDefinition(Guid.Empty, null, "Test system prompt.", IsBuiltIn: true));
            promptService.GetPromptAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<PromptDefinition?>(null));

            var skillProvider = Substitute.For<ISkillPromptProvider>();
            skillProvider.GetPrompt(Arg.Any<ToolCallStatus>()).Returns(string.Empty);

            var httpFactory = Substitute.For<IHttpClientFactory>();
            httpFactory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(_handler, false));

            var modelFactory = new ModelSessionFactory(
                httpFactory,
                NullLoggerFactory.Instance,
                new Everywhere.Authentication.AuthenticationProviderRegistry(),
                new Everywhere.Authentication.AuthenticationHttpHandlerFactory(Substitute.For<System.Net.IWebProxy>()));
            VisualService = new ChatVisualService(new InMemoryHostConnectionSource(_clientConnection));
            _disposables.Add(VisualService);

            ChatService = new ChatService(
                ContextManager,
                Plugins,
                modelFactory,
                specializations,
                blobs,
                Settings,
                promptService,
                skillProvider,
                ModAttachments,
                new ChatToolRulesetRegistry(),
                Statistics,
                VisualService,
                Substitute.For<IVisualContextScanEffect>(),
                services,
                new CapturingLogger<ChatService>(Logs));

            Assistant = new CustomAssistant
            {
                Configuration = new AdvancedAssistantConfiguration
                {
                    Schema = ModelProviderSchema.GoogleInteractions,
                    Endpoint = "https://fixture.invalid/v1",
                    ModelId = "gemini-test",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text
                }
            };
            Settings.Model.CustomAssistants.Add(Assistant);
            Settings.Model.SelectedCustomAssistant = Assistant;
        }

        public void ConfigureHandler(Func<int, JsonElement, CancellationToken, Task<HttpResponseMessage>> handler) =>
            _handler.Configure(handler);

        public async Task<RemoteVisualContext> AttachVisualContextAsync(int maximumRetainedTurnCount)
        {
            var client = new AutomationHostClient(_clientConnection);
            var context = await client.CreateContextAsync(maximumRetainedTurnCount);
            await context.EnsureTurnAsync();
            Root.VisualState.ReplaceContext(_clientConnection, context);
            return context;
        }

        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

        // Tests with an active MCP transport must let the dispatcher run during shutdown.
        public async ValueTask DisposeAsync()
        {
            await Plugins.DisposeAsync().ConfigureAwait(false);
            await ContextManager.DisposeAsync().ConfigureAwait(false);
            _disposables.Dispose();
            await _clientConnection.DisposeAsync().ConfigureAwait(false);
            await _serverConnection.DisposeAsync().ConfigureAwait(false);
            await _automationSession.DisposeAsync().ConfigureAwait(false);
            _handler.Dispose();
            _db.Dispose();
        }
    }

    private sealed class InMemoryHostConnectionSource(RpcConnection connection) : IHostConnectionSource
    {
        public ValueTask<RpcConnection> GetConnectionAsync(ProcessRole role, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(connection);

        public async IAsyncEnumerable<RpcConnection> WatchConnectionsAsync(
            ProcessRole role,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return connection;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private static async Task<ChatPluginUserInterfaceConsentRequestItem> WaitForConsentItemAsync(RootChatContext root, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            var item = root.UserInterfaceBroker.ChatPluginUserInterfaceItems
                .OfType<ChatPluginUserInterfaceConsentRequestItem>()
                .FirstOrDefault();
            if (item is not null)
            {
                return item;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("Timed out waiting for consent request item.");
    }

    private sealed class CapturingLogger<T>(List<string> logs) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            logs.Add($"[{logLevel}] {formatter(state, exception)} {exception}");
        }
    }

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        private Func<int, JsonElement, CancellationToken, Task<HttpResponseMessage>>? _handler;

        public List<JsonElement> Requests { get; } = [];

        public void Configure(Func<int, JsonElement, CancellationToken, Task<HttpResponseMessage>> handler) =>
            _handler = handler;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var clone = doc.RootElement.Clone();
            int count;
            lock (Requests)
            {
                Requests.Add(clone);
                count = Requests.Count;
            }

            if (_handler is null) return CreateTextSseResponse("ok");
            return await _handler(count, clone, cancellationToken);
        }
    }

    private static HttpResponseMessage CreateTextSseResponse(string text)
    {
        var frames = new[]
        {
            JsonSerializer.Serialize(new
            {
                event_type = "step.start",
                index = 0,
                step = new
                {
                    type = "model_output",
                    content = new[] { new { type = "text", text } }
                }
            }),
            """{"event_type":"step.stop","index":0}""",
            """{"event_type":"interaction.completed","interaction":{"id":"r1","status":"completed"}}"""
        };
        return BuildSse(frames);
    }

    private static HttpResponseMessage CreateToolBatchSseResponse(params (string Id, string Name, string ArgsJson)[] calls)
    {
        var frames = new List<string>(calls.Length * 2 + 1);
        for (var i = 0; i < calls.Length; i++)
        {
            var (id, name, argsJson) = calls[i];
            using var argsDoc = JsonDocument.Parse(argsJson);
            frames.Add(
                JsonSerializer.Serialize(new
                {
                    event_type = "step.start",
                    index = i,
                    step = new
                    {
                        type = "function_call",
                        id,
                        name,
                        arguments = argsDoc.RootElement
                    }
                }));
            frames.Add(JsonSerializer.Serialize(new { event_type = "step.stop", index = i }));
        }

        frames.Add("""{"event_type":"interaction.completed","interaction":{"id":"rt","status":"requires_action"}}""");
        return BuildSse(frames);
    }

    private static HttpResponseMessage CreateApprovalDecisionSseResponse(string decision) =>
        CreateToolBatchSseResponse(
            ("call-approve", "submit_approval", JsonSerializer.Serialize(new { decision, reason = "ok" })));

    private static HttpResponseMessage BuildSse(IEnumerable<string> frames) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(string.Concat(frames.Select(static f => $"data: {f}\n\n")), Encoding.UTF8, "text/event-stream")
        };
}
