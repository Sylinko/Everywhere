using System.Text.Json;
using Avalonia.Headless.NUnit;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Chat.Plugins.BuiltIn;
using Everywhere.Chat.Plugins.BuiltIn.FileSystem;
using Everywhere.Configuration;
using Everywhere.Core.Tests.Chat;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.ProcessIsolation.Watchdog;
using Everywhere.Prompting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Tabler.Avalonia;
using MEAI = Microsoft.Extensions.AI;

namespace Everywhere.Core.Tests.Harness;

public sealed partial class QueueAndSteerTests
{
    [AvaloniaTest]
    [TestCase(new[] { 100, 7000 }, new[] { 100, 7000 })]
    [TestCase(new[] { 4100, 4100 }, new[] { 4100, 4100 })]
    [TestCase(new[] { 9000, 1000 }, new[] { 9000, 1000 })]
    [TestCase(new[] { 9000, 1001 }, new[] { 6999, 1001 })]
    [TestCase(new[] { 9000, 2000 }, new[] { 6000, 2000 })]
    [TestCase(new[] { 100, 300, 6000, 9000 }, new[] { 100, 300, 3800, 3800 })]
    [TestCase(new[] { 25000, 101 }, new[] { 7899, 101 })]
    public async Task ToolBatch_WhenResultLengthsDiffer_UsesSpareTokensWithoutSpillingShortResults(int[] lengths, int[] expected)
    {
        // Each word is one token. A shortened result's share must cover its entire
        // model-facing representation, including the actual workspace path.
        var outputs = lengths.Select(length => string.Concat(Enumerable.Repeat(" sample", length))).ToArray();
        var index = 0;
        using var harness = new TestChatHarness(new SteerTestPlugin(onSerialTool: () => outputs[index++]));
        var calls = lengths.Select((_, i) => ($"call-{i}", "serial_probe", "{}")).ToArray();
        harness.ConfigureHandler((n, _, _) => Task.FromResult(n == 1
            ? CreateToolBatchSseResponse(calls)
            : CreateTextSseResponse("Done.")));

        await harness.ChatService.SendMessageAsync(harness.Root, new UserChatMessage("Run the batch", []), harness.Assistant);
        await WaitUntilAsync(() => !harness.Root.IsBusy, TimeSpan.FromSeconds(10));
        var results = harness.Requests[1].GetProperty("input").EnumerateArray()
            .Where(step => step.GetProperty("type").GetString() == "function_result")
            .ToArray();
        var directory = Path.Combine(harness.Root.WorkingDirectory, ToolOutputWriter.OutputDirectoryName);
        var files = Directory.Exists(directory) ? Directory.GetFiles(directory, "*.txt") : [];
        Assert.That(results, Has.Length.EqualTo(lengths.Length));
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(files, Has.Length.EqualTo(lengths.Where((length, i) => length > expected[i]).Count()));
        for (var i = 0; i < results.Length; i++)
        {
            var reply = GetToolResultText(results[i]);
            Assert.That(results[i].GetProperty("call_id").GetString(), Is.EqualTo($"call-{i}"));
            if (lengths[i] == expected[i])
            {
                Assert.That(reply, Is.EqualTo(outputs[i]));
                continue;
            }

            var tokens = TokenHelper.EstimateTokenCount(reply);
            Assert.That(tokens, Is.InRange(expected[i] - 8, expected[i]));
            var path = files.Single(file => reply.Contains(Path.GetFileName(file), StringComparison.Ordinal));
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo(outputs[i]));
        }
    }

    [AvaloniaTest]
    public async Task ToolBatch_WhenModAttachmentsShareTheBudget_ReservesSummariesAndBodiesWithoutReplacingMedia()
    {
        var report = string.Concat(Enumerable.Repeat(" report", 6000));
        var caption = string.Concat(Enumerable.Repeat(" caption", 3000));
        var fallback = string.Concat(Enumerable.Repeat(" sample", 3000));
        var plugin = new SteerTestPlugin(onSerialTool: () => report);
        var header = new DirectLocaleKey("Note");
        plugin.AddAttachmentTool("photo", new ModAttachment(header, "author.slash:photo", TablerIconKind.Photo));
        plugin.AddAttachmentTool("note", new ModAttachment(header, "missing.mod:note", TablerIconKind.Note, fallbackPrompt: fallback));
        await using var harness = new TestChatHarness(plugin);
        harness.Assistant.Configuration.InputModalities = Modalities.Text | Modalities.Image;
        var handler = Substitute.For<IModAttachmentHandler>();
        handler.LocalTypeId.Returns("photo");
        handler.GetSummaryText(Arg.Any<ModAttachment>()).Returns("Photo with caption");
        handler.When(x => x.BuildModelContent(Arg.Any<ModAttachment>(), Arg.Any<IList<MEAI.AIContent>>()))
            .Do(call =>
            {
                var contents = call.Arg<IList<MEAI.AIContent>>();
                contents.Add(new MEAI.TextContent(caption));
                contents.Add(new MEAI.DataContent(Convert.FromBase64String(McpTestServer.Image), "image/png"));
            });
        await using var registration = harness.ModAttachments.Register(ModAttachmentTests.CreateModContext("author.slash"), handler);
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("photo", "photo", "{}"), ("note", "note", "{}"), ("report", "serial_probe", "{}"))
            : CreateTextSseResponse("Done.")));

        await harness.ChatService.SendMessageAsync(harness.Root, new UserChatMessage("Read both notes and the report.", []), harness.Assistant);
        await WaitUntilAsync(() => !harness.Root.IsBusy, TimeSpan.FromSeconds(10));

        var input = harness.Requests[1].GetProperty("input").EnumerateArray().TakeLast(4).ToArray();
        var results = input.Take(3).Select(GetToolResultText).ToArray();
        var parts = input[^1].GetProperty("content").EnumerateArray().ToArray();
        var image = parts.Single(part => part.GetProperty("type").GetString() == "image");
        var texts = parts.Where(part => part.GetProperty("type").GetString() == "text")
            .Select(part => part.GetProperty("text").GetString() ?? string.Empty)
            .ToArray();
        var tokens = results.Concat(texts).Sum(TokenHelper.EstimateTokenCount);
        var path = Directory.GetFiles(Path.Combine(harness.Root.WorkingDirectory, ToolOutputWriter.OutputDirectoryName)).Single();
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(results[0], Is.EqualTo("Photo with caption"));
        Assert.That(results[1], Is.EqualTo("Note"));
        Assert.That(results[2], Does.Contain(Path.GetFileName(path)));
        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo(report));
        Assert.That(texts, Does.Contain(caption));
        Assert.That(texts.Any(text => text.Contains(fallback)), Is.True);
        Assert.That(image.GetProperty("data").GetString(), Is.EqualTo(McpTestServer.Image));
        Assert.That(tokens, Is.InRange(ToolOutputWriter.DefaultMaxInlineTokens - 8, ToolOutputWriter.DefaultMaxInlineTokens));
    }

    [AvaloniaTest]
    public async Task ToolBatch_WhenViewImageFails_SharesOnlyTheBudgetLeftAfterTheError()
    {
        // Without the native result both text outputs fit exactly. A failed view has
        // no image description, but its path and error still go to the model.
        var text = string.Concat(Enumerable.Repeat(" sample", 2048));
        var plugin = new SteerTestPlugin(onSerialTool: () => text);
        await using var harness = new TestChatHarness(plugin, shouldIncludeEssentialPlugin: true);
        harness.Assistant.Configuration.ContextLimit = 8192;
        harness.Assistant.Configuration.InputModalities = Modalities.Text | Modalities.Image;
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(
                ("first", "serial_probe", "{}"),
                ("image", "view_image", """{"paths":["missing-photo.png"]}"""),
                ("second", "serial_probe", "{}"))
            : CreateTextSseResponse("Done.")));

        await harness.ChatService.SendMessageAsync(harness.Root, new UserChatMessage("Check the photo and both reports.", []), harness.Assistant);
        await WaitUntilAsync(() => !harness.Root.IsBusy, TimeSpan.FromSeconds(10));

        var results = harness.Requests[1].GetProperty("input").EnumerateArray().TakeLast(3).Select(GetToolResultText).ToArray();
        var tokens = results.Select(TokenHelper.EstimateTokenCount).ToArray();
        var share = (4096 - tokens[1]) / 2;
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(results[1], Does.Contain("missing-photo.png").And.Contain("Could not view image"));
        Assert.That(tokens.Sum(), Is.LessThanOrEqualTo(4096));
        Assert.That(tokens[0], Is.InRange(share - 8, share + 1));
        Assert.That(tokens[2], Is.InRange(share - 8, share + 1));
    }

    [AvaloniaTest]
    public async Task ToolBatch_WhenViewImageUsesAnMcpReference_SendsTheImageOnlyAfterTheExplicitCall()
    {
        using var rpc = new McpTestServer();
        await using var harness = new TestChatHarness(shouldIncludeEssentialPlugin: true);
        EnableMcpSearch(harness, rpc);
        harness.Assistant.Configuration.InputModalities = Modalities.Text | Modalities.Image;
        harness.ConfigureHandler((number, request, _) =>
        {
            if (number == 1)
            {
                return Task.FromResult(CreateToolBatchSseResponse(("search", "mcp__lookup_file", """{"query":"rose"}""")));
            }

            if (number == 2)
            {
                // The model must be able to use the reference without access to the blob manifest.
                var result = request.GetProperty("input").EnumerateArray().Last().GetProperty("result");
                var reference = result[1].GetProperty("text").GetString() ?? string.Empty;
                var path = reference.Split(": ", 2).Last();
                var arguments = JsonSerializer.Serialize(new { paths = new[] { path } });
                return Task.FromResult(CreateToolBatchSseResponse(("view", "view_image", arguments)));
            }

            return Task.FromResult(CreateTextSseResponse("Done."));
        });

        await harness.ChatService.SendMessageAsync(harness.Root, new UserChatMessage("Find the rose and inspect it.", []), harness.Assistant);
        await WaitUntilAsync(() => !harness.Root.IsBusy, TimeSpan.FromSeconds(10));

        Assert.That(harness.Requests, Has.Count.EqualTo(3));
        Assert.That(harness.Requests[1].GetProperty("input").GetRawText(), Does.Not.Contain(McpTestServer.Image));
        var last = harness.Requests[2].GetProperty("input").EnumerateArray().Last();
        var image = last.GetProperty("content").EnumerateArray().Single(part => part.GetProperty("type").GetString() == "image");
        Assert.That(image.GetProperty("data").GetString(), Is.EqualTo(McpTestServer.Image));
    }

    [AvaloniaTest]
    [TestCase(200, false)]
    [TestCase(300, true)]
    public async Task ToolBatch_WhenMcpCaptionsShareAReadPage_BudgetsTheDeliveredBlocks(int count, bool shouldSpill)
    {
        // Adjacent Markdown captions can merge. The larger batch exceeds its share
        // even after joining, so the file must preserve every line in order.
        var lines = Enumerable.Range(1, count).Select(ReleaseNote).ToArray();
        var content = new List<object>();
        foreach (var line in lines)
        {
            content.Add(new { type = "text", text = line });
        }

        content.Add(new { type = "image", mimeType = "image/png", data = McpTestServer.Image });
        using var rpc = new McpTestServer();
        rpc.ToolCallOverride = (_, id, _, _) => Task.FromResult(new HttpResponseMessage
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id, result = new { content } })
        });
        await using var harness = new TestChatHarness(fileHandlers: [new TextFileHandler()]);
        EnableMcpSearch(harness, rpc);
        harness.Assistant.Configuration.ContextLimit = 8192;
        harness.Assistant.Configuration.InputModalities = Modalities.Text | Modalities.Image;
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.md");
        try
        {
            await File.WriteAllLinesAsync(path, Enumerable.Repeat("release notes", 2500));
            harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
                ? CreateToolBatchSseResponse(
                    ("read", "read_file", JsonSerializer.Serialize(new { path })),
                    ("search", "mcp__lookup_file", """{"query":"release notes"}"""))
                : CreateTextSseResponse("Done.")));

            await harness.ChatService.SendMessageAsync(harness.Root, new UserChatMessage("Find release notes.", []), harness.Assistant);
            await WaitUntilAsync(() => !harness.Root.IsBusy, TimeSpan.FromSeconds(10));

            var results = harness.Requests[1].GetProperty("input").EnumerateArray().TakeLast(2).ToArray();
            var page = GetToolResultText(results[0]);
            var rows = page.AsSpan().Count(": release notes");
            var parts = results[1].GetProperty("result").EnumerateArray().ToArray();
            Assert.That(parts.Select(part => part.GetProperty("type").GetString()), Is.All.EqualTo("text"));
            var blocks = parts.Select(part => part.GetProperty("text").GetString()).ToArray();
            var preview = string.Join('\n', blocks.SkipLast(1));
            var fullText = string.Join('\n', lines);
            var directory = Path.Combine(harness.Root.WorkingDirectory, ToolOutputWriter.OutputDirectoryName);
            var files = Directory.Exists(directory) ? Directory.GetFiles(directory) : [];
            Assert.That(files, Has.Length.EqualTo(shouldSpill ? 1 : 0));
            using var assertions = Assert.EnterMultipleScope();
            Assert.That(rows, Is.Positive);
            Assert.That(page, Does.Contain($"Continue with offset={rows + 1}."));
            Assert.That(blocks[^1], Does.Contain("image/png").And.Contain("view_image").And.Not.Contain(McpTestServer.Image));
            Assert.That(TokenHelper.EstimateTokenCount(page) + blocks.Sum(TokenHelper.EstimateTokenCount), Is.LessThanOrEqualTo(4096));
            if (shouldSpill)
            {
                Assert.That(preview, Does.Contain(Path.GetFileName(files[0])).And.Contain(lines[0]).And.Contain(lines[^1]));
                Assert.That(await File.ReadAllTextAsync(files[0]), Is.EqualTo($"{fullText}\n{blocks[^1]}"));
            }
            else
            {
                Assert.That(preview, Is.EqualTo(fullText));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaTest]
    public async Task ToolBatch_WhenStoppedMidBatch_ResumesWithSharedPreviewsWithoutReplayingTools()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outputs = new[]
        {
            string.Concat(Enumerable.Repeat(" first", 12000)),
            string.Concat(Enumerable.Repeat(" second", 7000))
        };
        var calls = 0;
        var plugin = new SteerTestPlugin(
            onSerialTool: () => outputs[calls++],
            onConsentTool: async (_, _, ct) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return "unreachable";
            });
        using var harness = new TestChatHarness(plugin);
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(
                ("spilled", "serial_probe", "{}"),
                ("inline", "serial_probe", "{}"),
                ("blocked", "consent_probe", "{}"),
                ("unstarted", "serial_probe", "{}"))
            : CreateTextSseResponse("Done.")));

        var root = harness.Root;
        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Run the batch", []), harness.Assistant);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var directory = Path.Combine(root.WorkingDirectory, ToolOutputWriter.OutputDirectoryName);
        var original = Directory.GetFiles(directory).Single();
        root.Cancel();
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(10));

        var assistant = root.Data.SelectedNodes.Select(node => node.Message).OfType<AssistantChatMessage>().Single();
        var span = assistant.Items.OfType<AssistantChatMessageFunctionCallSpan>().Single();
        Assert.That(assistant.IsCanceled, Is.True);
        Assert.That(span.Items[^1].Results, Is.Empty);
        Assert.That(harness.ChatService.CanResume(root), Is.True);
        harness.ChatService.Resume(root);
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(10));

        var replies = harness.Requests[1].GetProperty("input").EnumerateArray()
            .Where(step => step.GetProperty("type").GetString() == "function_result")
            .Select(GetToolResultText)
            .ToArray();
        var files = Directory.GetFiles(directory);
        Assert.That(replies, Has.Length.EqualTo(4));
        Assert.That(files, Has.Length.EqualTo(2));
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(calls, Is.EqualTo(outputs.Length));
        Assert.That(replies[0], Does.Contain(Path.GetFileName(original)));
        // Only published results share the budget. History supplies a separate interruption
        // notice for the last call, which never ran.
        var share = (ToolOutputWriter.DefaultMaxInlineTokens - TokenHelper.EstimateTokenCount(replies[2])) / 2;
        for (var i = 0; i < outputs.Length; i++)
        {
            Assert.That(TokenHelper.EstimateTokenCount(replies[i]), Is.InRange(share - 8, share + 1));
            var path = files.Single(file => replies[i].Contains(Path.GetFileName(file), StringComparison.Ordinal));
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo(outputs[i]));
        }
    }

    [AvaloniaTest]
    public async Task Terminal_WhenBatchContainsShortAndStreamingCommands_KeepsTheOriginalLogAndExitStatus()
    {
        var settings = new Settings(Substitute.For<IServiceProvider>());
        var plugin = new TerminalPlugin(settings, Substitute.For<IWatchdogManager>(), NullLogger<TerminalPlugin>.Instance)
        {
            ForegroundBudget = Timeout.InfiniteTimeSpan
        };
        using var harness = new TestChatHarness(plugin);
        harness.Settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(plugin)] = true;
        var command = OperatingSystem.IsWindows()
            ? "Write-Output 'BEGIN'; Write-Output (('1,2,3,4,5,6' + [Environment]::NewLine) * 3500); Write-Output 'END'"
            : "echo BEGIN; printf '1,2,3,4,5,6%.0s\\n' {1..3500}; echo END";
        var arguments = JsonSerializer.Serialize(new { description = "Long command", command });
        harness.ConfigureHandler((n, _, _) => Task.FromResult(n == 1
            ? CreateToolBatchSseResponse(
                ("long", "execute_in_terminal", arguments),
                ("short", "execute_in_terminal", """{"description":"Short command","command":"echo SHORT"}"""))
            : CreateTextSseResponse("Done.")));

        await harness.ChatService.SendMessageAsync(harness.Root, new UserChatMessage("Run both commands", []), harness.Assistant);
        await WaitUntilAsync(() => !harness.Root.IsBusy, TimeSpan.FromSeconds(20));
        var input = harness.Requests[1].GetProperty("input").EnumerateArray().TakeLast(2).ToArray();
        var preview = GetToolResultText(input[0]);
        var directory = Path.Combine(harness.Root.WorkingDirectory, ToolOutputWriter.OutputDirectoryName);
        var path = Directory.GetFiles(directory).Single();
        var log = await File.ReadAllTextAsync(path);
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(path, Does.EndWith(".log"));
        Assert.That(log, Does.Contain("BEGIN").And.Contain("END").And.Contain("Exit code: 0"));
        Assert.That(preview, Does.Contain(Path.GetFileName(path)).And.Not.Contain("BEGIN").And.Contain("END").And.Contain("Exit code: 0"));
        Assert.That(TokenHelper.EstimateTokenCount(preview), Is.GreaterThan(7000));
        var tokens = input.Sum(step => TokenHelper.EstimateTokenCount(GetToolResultText(step)));
        Assert.That(tokens, Is.LessThanOrEqualTo(ToolOutputWriter.DefaultMaxInlineTokens));
        Assert.That(GetToolResultText(input[1]), Does.Contain("SHORT").And.Not.Contain("spilled to file"));
    }

    // Gemini sends plain results as strings and rich results as content blocks.
    // Count the decoded text, not JSON keys, escapes or the surrounding array.
    private static string GetToolResultText(JsonElement step)
    {
        var result = step.GetProperty("result");
        if (result.ValueKind == JsonValueKind.String) return result.GetString() ?? string.Empty;

        return result.EnumerateArray().Single().GetProperty("text").GetString() ?? string.Empty;
    }
}
