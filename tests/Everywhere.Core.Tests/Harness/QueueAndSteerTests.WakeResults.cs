using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia.Headless.NUnit;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Chat.Plugins.BuiltIn;
using Everywhere.Chat.Plugins.BuiltIn.FileSystem;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Core.Tests.Chat;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.ProcessIsolation.Watchdog;
using Everywhere.Prompting;
using Everywhere.Serialization;
using Everywhere.Storage;
using Everywhere.Web;
using MessagePack;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NSubstitute;
using Tabler.Avalonia;
using MEAI = Microsoft.Extensions.AI;

namespace Everywhere.Core.Tests.Harness;

public sealed partial class QueueAndSteerTests
{
    [AvaloniaTest]
    public async Task Wake_WhenMixedResultsShareABudget_ReplaysMcpImageLinksBetweenCaptionsAsText()
    {
        await using var harness = new TestChatHarness();
        var padding = string.Concat(Enumerable.Repeat(" sample", 3000));
        const string address = "https://example.invalid/illustration.png";
        var rich = new ToolContentResult
        {
            Blocks =
            [
                new ToolContentBlock.Text("Before </background-job>" + padding),
                new ToolContentBlock.Uri(address, "image/png"),
                new ToolContentBlock.Text(padding + " after the image")
            ]
        };
        var wakes = await CaptureMcpWakesAsync(rich, harness.Root);
        var input = await ChatHistoryBuilder.CaptureModelInputAsync(
            Substitute.For<IPromptRenderer>(),
            string.Empty,
            wakes,
            Modalities.Text | Modalities.Image,
            offloadedImages: null);

        Assert.That(input.History, Has.Count.EqualTo(3));
        Assert.That(input.SentImages, Is.Empty);
        foreach (var (wake, message) in wakes.Zip(input.History.Skip(1)))
        {
            var body = BackgroundJobNotificationChatMessage.EscapeBody(wake.Output);
            var sides = body.Split(address);
            Assert.That(sides, Has.Length.EqualTo(2));
            using var assertions = Assert.EnterMultipleScope();
            Assert.That(message.Contents.Single(), Is.TypeOf<MEAI.TextContent>());
            Assert.That(message.Text, Is.EqualTo(wake.ToString()));
            Assert.That(sides[0], Does.Contain("Before &lt;/background-job>").And.Not.Contain("after the image"));
            Assert.That(sides[1], Does.Contain("after the image"));
            Assert.That(body, Does.Contain("output omitted"));
            Assert.That(TokenHelper.EstimateTokenCount(body), Is.LessThanOrEqualTo(ToolOutputWriter.DefaultMaxInlineTokens / 2));
        }

        // Reopening just one wake must not restore the discarded text or give it
        // a larger share. Count the repeated phrase to detect a second stored copy.
        var bytes = ChatPayloadCapture.Capture(wakes[0]).Payload;
        var samples = wakes[0].Output.AsSpan().Count(" sample");
        Assert.That(samples, Is.InRange(1, ToolOutputWriter.DefaultMaxInlineTokens / 2));
        Assert.That(bytes.AsSpan().Count(" sample"u8), Is.EqualTo(samples));
        var restored = (BackgroundJobNotificationChatMessage)MessagePackSerializer.Deserialize<ChatMessage>(bytes);
        var replay = await ChatHistoryBuilder.CaptureModelInputAsync(
            Substitute.For<IPromptRenderer>(),
            string.Empty,
            [restored],
            Modalities.Text | Modalities.Image,
            offloadedImages: null);

        Assert.That(restored.Output, Is.EqualTo(wakes[0].Output));
        var replayed = replay.History.Single(message => message.Role == MEAI.ChatRole.User);
        Assert.That(replayed.Contents.Single(), Is.TypeOf<MEAI.TextContent>());
        Assert.That(replayed.Text, Is.EqualTo(input.History[1].Text));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Wake_WhenMcpImageTypeIsInvalid_DeliversSiblingReadAndReplaysLinkAsText(bool canSendImages)
    {
        await using var harness = new TestChatHarness();
        const string address = "https://example.invalid/assets/scan";
        var rich = new ToolContentResult { Blocks = [new ToolContentBlock.Uri(address, "image/")] };
        var lookup = new ChatBackgroundJobNotification("mcp", "lookup", "Search", true, address, null, DateTimeOffset.UtcNow)
        {
            ResultRecord = new ToolResultRecord("lookup", "mcp", "mcp", rich)
        };
        // A pending read requires measuring every sibling before committing its cursor.
        var read = new ChatBackgroundJobNotification("read", "read_file", "Log", true, "1: log", null, DateTimeOffset.UtcNow)
        {
            RenderPage = static _ => "1: log"
        };

        var wakes = BackgroundJobNotificationChatMessage.CreateBatch([read, lookup], 8192, harness.Root);
        var input = await ChatHistoryBuilder.CaptureModelInputAsync(
            Substitute.For<IPromptRenderer>(),
            string.Empty,
            wakes,
            canSendImages ? Modalities.Text | Modalities.Image : Modalities.Text,
            offloadedImages: null);

        Assert.That(input.History, Has.Count.EqualTo(3));
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(input.History[1].Text, Does.Contain("1: log"));
        Assert.That(input.History[2].Text, Does.Contain(address));
        Assert.That(input.SentImages, Is.Empty);
    }

    [AvaloniaTest]
    [TestCase(2000, "Item {0}", false)]
    [TestCase(3500, "OK", false)]
    [TestCase(3000, "Item {0}", true)]
    public async Task Wake_WhenMcpTextBlocksShareABudget_CountsSeparatorsAndKeepsRecoveryPaths(
        int count,
        string lineFormat,
        bool shouldSpill)
    {
        await using var harness = new TestChatHarness();
        var directory = harness.Root.WorkingDirectory;
        const string address = "https://example.invalid/text";
        var lines = Enumerable.Range(0, count).Select(i => string.Format(lineFormat, i)).ToArray();
        var rich = new ToolContentResult
        {
            Blocks = [.. lines.Select(line => new ToolContentBlock.Text(line)), new ToolContentBlock.Uri(address, "text/plain")]
        };
        var wakes = await CaptureMcpWakesAsync(rich, harness.Root);
        var input = await ChatHistoryBuilder.CaptureModelInputAsync(
            Substitute.For<IPromptRenderer>(),
            string.Empty,
            wakes,
            Modalities.Text,
            offloadedImages: null,
            context: harness.Root);

        var expected = string.Join('\n', lines.Append(address));
        var outputDirectory = Path.Combine(directory, ToolOutputWriter.OutputDirectoryName);
        var files = Directory.Exists(outputDirectory) ? Directory.GetFiles(outputDirectory) : [];
        Assert.That(files, Has.Length.EqualTo(shouldSpill ? 2 : 0));
        Assert.That(input.History, Has.Count.EqualTo(3));
        foreach (var (wake, message) in wakes.Zip(input.History.Skip(1)))
        {
            Assert.That(message.Text, Is.EqualTo(wake.ToString()));
            var body = wake.Output;
            Assert.That(TokenHelper.EstimateTokenCount(body), Is.LessThanOrEqualTo(ToolOutputWriter.DefaultMaxInlineTokens / 2));
            Assert.That(body, Does.Contain(lines[0]).And.Contain(lines[^1]).And.Contain(address));
            if (shouldSpill)
            {
                var file = files.Single(path => wake.Output.Contains(path, StringComparison.Ordinal));
                Assert.That(body, Does.Contain($"[Output spilled to file: {file}]"));
                Assert.That(await File.ReadAllTextAsync(file), Is.EqualTo(expected));
            }
            else
            {
                Assert.That(body, Does.Contain("output omitted"));
            }
        }
    }

    [AvaloniaTest]
    public async Task Wake_WhenManyMcpCaptionsShareTheBudget_KeepsTheWholeSpillReferenceWithoutJobLookup()
    {
        await using var harness = new TestChatHarness();
        var directory = harness.Root.WorkingDirectory;
        const string address = "https://example.invalid/map.png";
        var caption = string.Concat(Enumerable.Repeat(" part", 80));
        var blocks = Enumerable.Range(0, 250).Select(i => new ToolContentBlock.Text($"Caption {i}:{caption}"));
        var rich = new ToolContentResult
        {
            Blocks = [.. blocks, new ToolContentBlock.Uri(address, "image/png")]
        };
        var wakes = await CaptureMcpWakesAsync(rich, harness.Root);

        // Without a live job registry the complete file reference is the only way back.
        var input = await ChatHistoryBuilder.CaptureModelInputAsync(
            Substitute.For<IPromptRenderer>(),
            string.Empty,
            wakes,
            Modalities.Text | Modalities.Image,
            offloadedImages: null);

        var files = Directory.GetFiles(Path.Combine(directory, ToolOutputWriter.OutputDirectoryName));
        Assert.That(files, Has.Length.EqualTo(2));
        Assert.That(input.History, Has.Count.EqualTo(3));
        foreach (var (wake, message) in wakes.Zip(input.History.Skip(1)))
        {
            var file = files.Single(path => wake.Output.Contains(Path.GetFileName(path), StringComparison.Ordinal));
            var relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
            Assert.That(message.Contents.Single(), Is.TypeOf<MEAI.TextContent>());
            Assert.That(message.Text, Does.Contain($"[Output spilled to file: {relative}]").And.Contain("Caption 0:").And.Contain("Caption 249:"));
            Assert.That(message.Text, Does.Contain(address));
            Assert.That(TokenHelper.EstimateTokenCount(message.Text), Is.LessThan(4200));
        }
    }

    private static async Task<BackgroundJobNotificationChatMessage[]> CaptureMcpWakesAsync(ToolContentResult rich, ChatContext context)
    {
        var pending = new List<ChatBackgroundJobNotification>();
        foreach (var id in new[] { "first", "second" })
        {
            var record = await ToolResultCapture.CaptureAsync(
                new ToolResultRecord("lookup", "mcp", id, rich),
                Substitute.For<IBlobStorage>(),
                CancellationToken.None,
                context.WorkingDirectory);
            var result = record.Result as ToolContentResult ?? throw new AssertionException("Expected structured MCP output.");
            var output = result.FormatNotificationText(record.Files, context.WorkingDirectory);
            pending.Add(new ChatBackgroundJobNotification(id, "lookup", "Search", true, output, null, DateTimeOffset.UtcNow)
            {
                ResultRecord = record
            });
        }

        return BackgroundJobNotificationChatMessage.CreateBatch(pending, 0, context);
    }

    [AvaloniaTest]
    public async Task Wake_WhenVisualTextPageNoLongerFits_RequestsRetryWithoutAnInvalidCursor()
    {
        await using var harness = new TestChatHarness();
        var page = string.Concat(Enumerable.Repeat(" A", 5500));
        var output = $"<visual-text target=1 offset=0 next={page.Length}>{page}</visual-text>";
        var pending = new[] { "a", "b" }.Select(id =>
            new ChatBackgroundJobNotification(id, "read_visual_text", "Screen", true, output, null, DateTimeOffset.UtcNow)
            {
                ResultRecord = new ToolResultRecord("read_visual_text", "visual", id, new VisualTextFunctionResult(null, output))
            }).ToArray();
        var wakes = BackgroundJobNotificationChatMessage.CreateBatch(pending, 0, harness.Root);
        var input = await ChatHistoryBuilder.CaptureModelInputAsync(
            Substitute.For<IPromptRenderer>(),
            string.Empty,
            wakes,
            Modalities.Text,
            offloadedImages: null);

        Assert.That(input.History, Has.Count.EqualTo(3));
        foreach (var (wake, message) in wakes.Zip(input.History.Skip(1)))
        {
            Assert.That(message.Text, Is.EqualTo(wake.ToString()));
            Assert.That(message.Text, Does.Contain("original offset").And.Contain("smaller limit").And.Not.Contain("next="));
        }
    }

    [AvaloniaTest]
    public async Task Wake_WhenWebSearchSharesTheBudget_PreservesTheTopResultAndFullJobOutput()
    {
        var pending = new TaskCompletionSource<IEnumerable<WebSearchResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connector = Substitute.For<IWebSearchEngineConnector>();
        connector.SearchAsync("releases", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => pending.Task.WaitAsync(call.Arg<CancellationToken>()));
        var registry = Substitute.For<IWebSearchEngineRegistry>();
        registry.TryCreateConnector(Arg.Any<string?>(), Arg.Any<IHttpClientFactory>()).Returns(connector);
        var plugin = new WebPlugin(
            new Settings(Substitute.For<IServiceProvider>()),
            registry,
            Substitute.For<IWebBrowserHost>(),
            Substitute.For<IHttpClientFactory>(),
            NullLogger<WebPlugin>.Instance)
        {
            ForegroundBudget = TimeSpan.Zero
        };
        await using var harness = new TestChatHarness(plugin);
        var root = harness.Root;
        harness.Settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(plugin)] = true;
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("search", "web_search", """{"query":"releases"}"""))
            : CreateTextSseResponse("Noted.")));

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Search.", []), harness.Assistant);
        await WaitUntilAsync(() => root.BackgroundJobs.HasActiveJobs && !root.HasForegroundOperation, TimeSpan.FromSeconds(5));

        // Both snippets fit the original result. Only one fits alongside the completed extraction.
        var padding = string.Concat(Enumerable.Repeat(" sample", 2500));
        var first = new WebSearchResult("Release notes" + padding) { Link = ReleaseUrl };
        var second = new WebSearchResult("Older changes" + padding) { Link = ChangelogUrl };
        root.PendingInputs.EnqueueWakeNotification(
            new ChatBackgroundJobNotification("extract", "web_extract", "Docs", true, padding + padding, null, DateTimeOffset.UtcNow));
        pending.SetResult([first, second]);
        await WaitUntilAsync(() => !root.IsBusy && harness.Requests.Count == 3, TimeSpan.FromSeconds(10));

        var last = harness.Requests[^1].GetProperty("input").EnumerateArray().Last();
        var text = last.GetProperty("content")[0].GetProperty("text").GetString() ?? string.Empty;
        var results = XElement.Parse(text).Elements("result");
        var wake = root.Data.SelectedNodes.Select(node => node.Message)
            .OfType<BackgroundJobNotificationChatMessage>()
            .Single(message => message.ToolName == "web_search");
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(results.First().Value, Is.EqualTo(first.Value));
        Assert.That(text, Does.Contain("output omitted").And.Not.Contain("Older changes"));
        Assert.That(text, Is.EqualTo(wake.ToString()));
        Assert.That(root.BackgroundJobs.ListJobs().Single().ReadLiveOutput(), Does.Contain(first.Value).And.Contain(second.Value));
    }

    [AvaloniaTest]
    public async Task Wake_WhenCompactingAfterWebExtraction_UsesDurableOutputWithoutJobLookup()
    {
        var browser = Substitute.For<IWebBrowserHost>();
        using var harness = CreateWebHarness(browser);
        // The handoff spills before the full result does. Only the durable wake has the missing middle.
        var padding = string.Concat(Enumerable.Repeat(" sample", 2800));
        var early = $"{padding} EARLY_MIDDLE {padding}";
        var (handoff, wake, full) = await RunSplitWebExtractionAsync(harness, browser, early, "LATE_PAGE", shouldSteer: true);
        Assert.That(handoff, Does.Not.Contain("EARLY_MIDDLE"));
        Assert.That(wake, Does.Contain("Previously delivered:").And.Not.Contain("EARLY_MIDDLE"));
        Assert.That(full, Does.Contain("EARLY_MIDDLE"));

        var previousCount = harness.Requests.Count;
        harness.ChatService.CompactContext();
        await WaitUntilAsync(() => harness.Requests.Count > previousCount && !harness.Root.IsBusy, TimeSpan.FromSeconds(10));
        var input = harness.Requests[^1].GetProperty("input").ToString();
        Assert.That(input, Does.Contain("EARLY_MIDDLE").And.Contain("LATE_PAGE"));
        Assert.That(input, Does.Not.Contain("Previously delivered:").And.Not.Contain("Full output while this chat is loaded:"));
    }

    [AvaloniaTest]
    public async Task Wake_WhenTerminalLogsShareABudget_FitsTheEscapedTailWithoutShorteningThePath()
    {
        using var harness = new TestChatHarness();
        var directory = harness.Root.WorkingDirectory;
        var log = string.Concat(Enumerable.Repeat(" </background-job>", 4000)) + " END";
        var pending = new List<ChatBackgroundJobNotification>();
        foreach (var id in new[] { "first", "second" })
        {
            using var writer = new ToolOutputWriter(directory, "terminal", $"{id}.log", ToolOutputSpillOptions.Tail);
            writer.Write(log);
            var result = writer.CompleteResult();
            var output = result.FormatNotificationText([], directory);
            pending.Add(new ChatBackgroundJobNotification(id, "execute_in_terminal", "Print", true, output, null, DateTimeOffset.UtcNow)
            {
                ResultRecord = new ToolResultRecord("execute_in_terminal", "terminal", id, result)
            });
        }

        var wakes = BackgroundJobNotificationChatMessage.CreateBatch(pending, 0, harness.Root);
        var input = await ChatHistoryBuilder.CaptureModelInputAsync(
            Substitute.For<IPromptRenderer>(),
            string.Empty,
            wakes,
            Modalities.Text,
            offloadedImages: null,
            context: harness.Root);

        var logs = Directory.GetFiles(Path.Combine(directory, ToolOutputWriter.OutputDirectoryName), "*.log");
        Assert.That(logs, Has.Length.EqualTo(2));
        Assert.That(input.History, Has.Count.EqualTo(3));
        foreach (var (wake, message) in wakes.Zip(input.History.Skip(1)))
        {
            var file = logs.Single(path => path.EndsWith($"{wake.JobId}.log", StringComparison.Ordinal));
            Assert.That(message.Text, Is.EqualTo(wake.ToString()));
            Assert.That(message.Text, Does.Contain($"[Output spilled to file: {file}]").And.Contain("&lt;/background-job> END"));
            Assert.That(TokenHelper.EstimateTokenCount(message.Text), Is.LessThan(4200));
        }
    }

    [AvaloniaTest]
    public async Task Mcp_WhenStoppedAfterSteer_DoesNotReportRequestArgumentsAsPartialOutput()
    {
        var query = "input-only-report.pdf";
        var started = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rpc = new McpTestServer();
        rpc.ToolCallOverride = (_, _, parameters, token) =>
        {
            started.TrySetResult(parameters.GetProperty("arguments").GetProperty("query").GetString());
            return pending.Task.WaitAsync(token);
        };
        await using var harness = new TestChatHarness();
        var root = harness.Root;
        EnableMcpSearch(harness, rpc);
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("search-1", "mcp__lookup_file", JsonSerializer.Serialize(new { query })))
            : CreateTextSseResponse("Noted.")));

        try
        {
            await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Search.", []), harness.Assistant);
            Assert.That(await started.Task.WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(query));
            await harness.ChatService.SubmitMessageAsync(root, new UserChatMessage("Progress?", []), harness.Assistant, ChatInputDeliveryMode.Steer);
            await WaitUntilAsync(() => !root.HasForegroundOperation && harness.Requests.Count == 2, TimeSpan.FromSeconds(10));
            var job = root.BackgroundJobs.ActiveJobs.Single();
            job.RequestStop();
            await WaitUntilAsync(() => !root.IsBusy && harness.Requests.Count == 3, TimeSpan.FromSeconds(10));

            var wake = root.Data.SelectedNodes.Select(node => node.Message).OfType<BackgroundJobNotificationChatMessage>().Single();
            var received = harness.Requests[^1].GetProperty("input").EnumerateArray().Last().GetProperty("content")[0].GetProperty("text").GetString();
            using var assertions = Assert.EnterMultipleScope();
            Assert.That(job.ErrorMessage, Is.EqualTo("Stopped."));
            Assert.That(job.Output, Is.Null.Or.Empty);
            Assert.That(wake.ErrorMessage, Is.EqualTo("Stopped."));
            Assert.That(wake.Output, Is.Empty);
            // The query value is a valid job label, but the request JSON is not output.
            Assert.That(received, Does.Contain("Stopped.").And.Not.Contain("\"query\""));
        }
        finally
        {
            pending.TrySetCanceled();
        }
    }

    [AvaloniaTest]
    public async Task Wake_WhenSteeredMcpReturnsLongMixedOutput_SpillsOnceAndReplaysTheImageReferenceInOrder()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var before = "Before </background-job>" + string.Concat(Enumerable.Repeat(" first", 12000));
        var after = string.Concat(Enumerable.Repeat(" second", 12000)) + " after the image";
        using var rpc = new McpTestServer();
        rpc.ToolCallOverride = async (_, id, _, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            var result = new
            {
                content = new object[]
                {
                    new { type = "text", text = before },
                    new { type = "image", mimeType = "image/png", data = McpTestServer.Image },
                    new { type = "text", text = after }
                },
                _meta = new { trace = "private-marker" }
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }), Encoding.UTF8, "application/json")
            };
        };
        await using var harness = new TestChatHarness();
        var root = harness.Root;
        EnableMcpSearch(harness, rpc);
        harness.Assistant.Configuration.InputModalities = Modalities.Text | Modalities.Image;
        harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
            ? CreateToolBatchSseResponse(("search-1", "mcp__lookup_file", """{"query":"rose"}"""))
            : CreateTextSseResponse("Noted.")));
        try
        {
            await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Search.", []), harness.Assistant);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await harness.ChatService.SubmitMessageAsync(root, new UserChatMessage("Progress?", []), harness.Assistant, ChatInputDeliveryMode.Steer);
            await WaitUntilAsync(() => !root.HasForegroundOperation && harness.Requests.Count == 2, TimeSpan.FromSeconds(10));
            var job = root.BackgroundJobs.ActiveJobs.Single();
            Assert.That(harness.Requests[1].GetProperty("input").ToString(), Does.Contain(job.JobId));
        }
        finally
        {
            release.TrySetResult();
        }

        await WaitUntilAsync(() => !root.IsBusy && harness.Requests.Count == 3, TimeSpan.FromSeconds(10));
        var input = harness.Requests[2].GetProperty("input").EnumerateArray().ToArray();
        var output = input[^1].GetProperty("content").EnumerateArray().Single();
        var text = output.GetProperty("text").GetString() ?? string.Empty;
        var spill = Directory.GetFiles(Path.Combine(root.WorkingDirectory, ToolOutputWriter.OutputDirectoryName)).Single();
        await harness.ContextManager.FlushPendingChatAsync(root, CancellationToken.None);
        await using var reopened = await new ChatTurnStorage(harness.DbFactory).LoadContextAsync(root.Data.Metadata.Id);
        foreach (var turn in reopened.Data.SelectedTurns) await reopened.EnsureTurnLoadedAsync(turn);
        var wake = reopened.Data.SelectedNodes.Select(node => node.Message).OfType<BackgroundJobNotificationChatMessage>().Single();
        var attachment = ChatMessageResources.GetToolFiles(wake).Single().Attachment;
        var replay = await ChatHistoryBuilder.CaptureModelInputAsync(
            Substitute.For<IPromptRenderer>(),
            string.Empty,
            [wake],
            Modalities.Text | Modalities.Image,
            offloadedImages: null,
            context: reopened);
        var sides = text.Split(attachment.FilePath);
        Assert.That(sides, Has.Length.EqualTo(2));
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(rpc.Requests.Count(request => request.Method == "tools/call"), Is.EqualTo(1));
        Assert.That(input.Count(step => step.GetProperty("type").GetString() == "function_result"), Is.EqualTo(1));
        Assert.That(output.GetProperty("type").GetString(), Is.EqualTo("text"));
        Assert.That(sides[0], Does.Contain("Before &lt;/background-job>"));
        Assert.That(sides[1], Does.Contain("after the image"));
        Assert.That(text, Does.Contain("view_image").And.Contain("image/png").And.Not.Contain(McpTestServer.Image));
        Assert.That(text, Does.Contain(Path.GetFileName(spill)).And.Not.Contain("private-marker"));
        Assert.That(await File.ReadAllTextAsync(spill), Does.Contain(before).And.Contain(attachment.FilePath).And.Contain(after));
        Assert.That(replay.SentImages, Is.Empty);
        Assert.That(replay.History[^1].Text, Is.EqualTo(text));
        Assert.That(File.Exists(attachment.FilePath), Is.True);
        Assert.That(ChatMessageResources.GetFileAttachments(wake).Single(), Is.SameAs(attachment));
    }

    [AvaloniaTest]
    [TestCase(8192, 2, null)]
    [TestCase(24000, 2, null)]
    [TestCase(8192, 1, null)]
    [TestCase(8192, 1, "view_image")]
    [TestCase(24000, 1, "view_image")]
    [TestCase(8192, 1, "mcp__lookup_file")]
    [TestCase(24000, 1, "mcp__lookup_file")]
    [TestCase(8192, 1, "fetch_releases")]
    [TestCase(24000, 1, "fetch_releases")]
    public async Task Wake_WhenReadsArriveWhileIdle_ResumesAtTheFirstUndeliveredLine(int contextLimit, int readCount, string? imageTool)
    {
        await using var harness = new TestChatHarness(fileHandlers: [new TextFileHandler()]);
        await using var registration = imageTool == "fetch_releases"
            ? harness.ModAttachments.Register(ModAttachmentTests.CreateModContext("author.slash"), new ReleaseNotesHandler())
            : null;
        var root = harness.Root;
        harness.Assistant.Configuration.ContextLimit = contextLimit;
        if (imageTool is not null)
        {
            harness.Assistant.Configuration.InputModalities = Modalities.Text | Modalities.Image;
        }

        harness.ConfigureHandler((_, _, _) => Task.FromResult(CreateTextSseResponse("Done.")));
        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Read the log", []), harness.Assistant);
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(5));

        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.log");
        try
        {
            await File.WriteAllLinesAsync(path, Enumerable.Repeat("release notes", 2500));
            var plugin = harness.Plugins.NativePlugins.OfType<FileSystemPlugin>().Single();
            var count = readCount + (imageTool is null ? 0 : 1);
            var limits = ToolOutputSpillOptions.Default.ForContext(contextLimit);

            // A single pending read can also outlive a switch to a narrower model.
            var originalBudget = count == 1 ? ToolOutputWriter.DefaultMaxInlineTokens : limits.MaxInlineTokens;
            var page = await plugin.ReadApprovalPageAsync(
                path,
                root.WorkingDirectory,
                1,
                2000,
                1,
                originalBudget,
                CancellationToken.None);
            var fullPage = page.Content.ToString();
            for (var i = 0; i < readCount; i++)
            {
                root.PendingInputs.EnqueueWakeNotification(
                    new ChatBackgroundJobNotification($"bg-{i}", "read_file", path, true, fullPage, null, DateTimeOffset.UtcNow)
                    {
                        RenderPage = page.RenderPage
                    });
            }

            if (imageTool == "view_image")
            {
                // The model receives the image description in addition to the short view_image result.
                using var stream = new MemoryStream(Convert.FromBase64String(McpTestServer.Image));
                var blob = await new BlobStorage(harness.DbFactory).StorageBlobAsync(stream, "image/png");
                var preview = new FileAttachment(new DirectLocaleKey("test.png"), blob.LocalPath, blob.Sha256, "image/png");
                var image = new ViewImageFunctionResult([new ViewImageItem.Success("test.png", preview, 1, 1, null, null)]);
                root.PendingInputs.EnqueueWakeNotification(
                    new ChatBackgroundJobNotification("view", "view_image", "Image", true, image.Value.ToString(), null, DateTimeOffset.UtcNow)
                    {
                        ResultRecord = new ToolResultRecord("view_image", "essential", "view", image)
                    });
            }
            else if (imageTool == "fetch_releases")
            {
                var attachment = new ModAttachment(new DirectLocaleKey("Changes"), "author.slash:releases", TablerIconKind.Sparkles);
                var (contents, output) = ChatHistoryBuilder.CaptureAttachmentOutput(attachment, harness.ModAttachments);
                var record = await ToolResultCapture.CaptureAsync(
                    new ToolResultRecord(imageTool, "slash", "mod", contents),
                    new BlobStorage(harness.DbFactory),
                    CancellationToken.None,
                    root.WorkingDirectory,
                    limits);
                root.PendingInputs.EnqueueWakeNotification(
                    new ChatBackgroundJobNotification("mod", imageTool, "Changes", true, output, null, DateTimeOffset.UtcNow)
                    {
                        ResultRecord = record
                    });
            }
            else if (imageTool is not null)
            {
                root.PendingInputs.EnqueueWakeNotification(await CaptureMarkdownWakeAsync(harness, limits));
            }

            // There is no live generation to lend the wake its budget, and the
            // original file is no longer available for a second read.
            File.Delete(path);
            Assert.That(root.GenerationContext, Is.Null);
            Assert.That(harness.ChatService.ResumePendingInputs(root), Is.True);
            await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(5));

            var wakes = root.Data.SelectedNodes.Select(node => node.Message).OfType<BackgroundJobNotificationChatMessage>().ToArray();
            Assert.That(wakes, Has.Length.EqualTo(count));
            Assert.That(harness.Requests, Has.Count.EqualTo(2));
            var delivered = harness.Requests[^1].GetProperty("input").EnumerateArray().TakeLast(count).ToArray();
            foreach (var (wake, item) in wakes.Take(readCount).Zip(delivered))
            {
                var text = item.GetProperty("content")[0].GetProperty("text").GetString() ?? string.Empty;
                var lines = Regex.Matches(text, @"(?m)^(\d+): release notes");
                using var assertions = Assert.EnterMultipleScope();
                Assert.That(lines, Is.Not.Empty);
                Assert.That(lines.Select(match => int.Parse(match.Groups[1].Value)), Is.EqualTo(Enumerable.Range(1, lines.Count)));
                Assert.That(text, Does.Contain($"Continue with offset={1 + lines.Count}.").And.Not.Contain("output omitted"));
                Assert.That(text, Is.EqualTo(wake.ToString()));
                Assert.That(wake.Output, Has.Length.LessThan(fullPage.Length));
            }

            if (imageTool is not null)
            {
                var parts = delivered[^1].GetProperty("content").EnumerateArray().ToArray();
                var pageTokens = TokenHelper.EstimateTokenCount(wakes[0].Output);
                Assert.That(pageTokens, Is.GreaterThan(limits.MaxInlineTokens / 2));
                if (imageTool == "mcp__lookup_file")
                {
                    // Text-only wakes carry the header and footer in the same block.
                    // Only the body, including the image reference, shares the read budget.
                    var text = parts.Single().GetProperty("text").GetString() ?? string.Empty;
                    var body = text[(wakes[^1].FormatHeader().Length + 2)..^"\n</background-job>".Length];
                    var imagePath = ChatMessageResources.GetToolFiles(wakes[^1]).Single().Attachment.FilePath;
                    using var assertions = Assert.EnterMultipleScope();
                    Assert.That(body, Does.Contain(imagePath).And.Contain("view_image").And.Not.Contain(McpTestServer.Image));
                    Assert.That(body, Does.Contain(string.Join('\n', Enumerable.Range(1, 100).Select(ReleaseNote))));
                    Assert.That(body, Does.Contain("Before &lt;/background-job>").And.Contain("after the image"));
                    Assert.That(pageTokens + TokenHelper.EstimateTokenCount(body), Is.LessThanOrEqualTo(limits.MaxInlineTokens));
                }
                else
                {
                    var (index, image) = parts.Index().Single(part => part.Item.GetProperty("type").GetString() == "image");
                    var captions = parts.Skip(1).SkipLast(1)
                        .Where(part => part.TryGetProperty("text", out _))
                        .Select(part => part.GetProperty("text").GetString())
                        .ToArray();
                    using var assertions = Assert.EnterMultipleScope();
                    Assert.That(image.GetProperty("data").GetString(), Is.EqualTo(McpTestServer.Image));
                    Assert.That(pageTokens + captions.Sum(TokenHelper.EstimateTokenCount), Is.LessThanOrEqualTo(limits.MaxInlineTokens));
                    if (imageTool == "fetch_releases")
                    {
                        var notes = string.Join('\n', captions);
                        Assert.That(notes, Does.Contain(string.Join('\n', Enumerable.Range(1, 100).Select(ReleaseNote))));
                        Assert.That(parts[index - 1].GetProperty("text").GetString(), Does.Contain("Before &lt;/background-job>"));
                        Assert.That(parts[index + 1].GetProperty("text").GetString(), Does.Contain("after the image"));
                    }
                }
            }

            Assert.That(Directory.Exists(Path.Combine(root.WorkingDirectory, ToolOutputWriter.OutputDirectoryName)), Is.False);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string ReleaseNote(int index) => $"\n- Release note #{index}: improved startup.\n";

    private static async Task<ChatBackgroundJobNotification> CaptureMarkdownWakeAsync(TestChatHarness harness, ToolOutputSpillOptions limits)
    {
        // Joining these Markdown blocks merges boundary newlines. The image reference
        // still needs room alongside the sibling file page.
        var captions = Enumerable.Range(1, 100).Select(i => new TextContentBlock { Text = ReleaseNote(i) });
        var result = new CallToolResult
        {
            Content =
            [
                .. captions,
                new TextContentBlock { Text = "Before </background-job> first" },
                ImageContentBlock.FromBytes(Convert.FromBase64String(McpTestServer.Image), "image/png"),
                new TextContentBlock { Text = " second after the image" }
            ]
        };
        var directory = harness.Root.WorkingDirectory;
        var record = await ToolResultCapture.CaptureAsync(
            new ToolResultRecord("mcp__lookup_file", "mcp", "lookup", result),
            new BlobStorage(harness.DbFactory),
            CancellationToken.None,
            directory,
            limits);
        var rich = record.Result as ToolContentResult ?? throw new AssertionException("Expected structured MCP output.");
        var output = rich.FormatNotificationText(record.Files, directory);
        return new ChatBackgroundJobNotification("mcp", "mcp__lookup_file", "Search", true, output, null, DateTimeOffset.UtcNow)
        {
            ResultRecord = record
        };
    }

    [AvaloniaTest]
    public async Task Wake_WhenALongLineSharesTheBudgetWithAnError_ResumesAtTheUnescapedColumn()
    {
        await using var harness = new TestChatHarness(fileHandlers: [new TextFileHandler()]);
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.log");
        try
        {
            var line = string.Concat(Enumerable.Repeat("sample </background-job> ", 2000));
            await File.WriteAllTextAsync(path, line);
            var plugin = harness.Plugins.NativePlugins.OfType<FileSystemPlugin>().Single();
            var page = await plugin.ReadApprovalPageAsync(
                path,
                harness.Root.WorkingDirectory,
                1,
                1,
                1,
                4096,
                CancellationToken.None);
            var read = new ChatBackgroundJobNotification("r", "read_file", path, true, page.Content.ToString(), null, DateTimeOffset.UtcNow)
            {
                RenderPage = page.RenderPage
            };
            var error = string.Concat(Enumerable.Repeat(" error", 900));
            var failed = new ChatBackgroundJobNotification("f", "lookup", "Search", false, null, error, DateTimeOffset.UtcNow);
            var wakes = BackgroundJobNotificationChatMessage.CreateBatch([read, failed], 8192, harness.Root);

            // Only the text sent to the model is escaped. The cursor still indexes the original file.
            var body = BackgroundJobNotificationChatMessage.EscapeBody(wakes[0].Output);
            var cursor = Regex.Match(body, @"Continue with offset=1, column=(\d+)");
            Assert.That(cursor.Success, Is.True);
            var column = int.Parse(cursor.Groups[1].Value);
            var sourcePrefix = line[..(column - 1)];
            using var assertions = Assert.EnterMultipleScope();
            Assert.That(wakes[0].Output, Does.Contain($"1: {sourcePrefix}{Environment.NewLine}"));
            Assert.That(body, Does.Contain("&lt;/background-job>"));
            Assert.That(TokenHelper.EstimateTokenCount(body), Is.InRange(2049, 4096 - TokenHelper.EstimateTokenCount(error)));
            Assert.That(wakes[1].ErrorMessage, Is.EqualTo(error));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void EnableMcpSearch(TestChatHarness harness, McpTestServer rpc)
    {
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(rpc, false));
        harness.Services.GetService(typeof(IHttpClientFactory)).Returns(http);
        harness.Services.GetService(typeof(IWatchdogManager)).Returns(Substitute.For<IWatchdogManager>());
        harness.Services.GetService(typeof(IKeyValueStorage)).Returns(Substitute.For<IKeyValueStorage>());
        harness.Services.GetService(typeof(IRuntimeManager)).Returns(Substitute.For<IRuntimeManager>());
        harness.Services.GetService(typeof(ILoggerFactory)).Returns(NullLoggerFactory.Instance);
        var plugin = harness.Plugins.CreateMcpPlugin(new HttpMcpTransportConfiguration
        {
            Name = "search",
            Endpoint = "https://search.invalid/mcp",
            TransportMode = HttpTransportMode.StreamableHttp
        });
        harness.Settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(plugin)] = true;
    }

    private sealed class ReleaseNotesHandler : IModAttachmentHandler
    {
        public string LocalTypeId => "releases";

        public void BuildModelContent(ModAttachment attachment, IList<MEAI.AIContent> contents)
        {
            for (var i = 1; i <= 100; i++)
            {
                contents.Add(new MEAI.TextContent(ReleaseNote(i)));
            }

            contents.Add(new MEAI.TextContent("Before </background-job> first"));
            contents.Add(new MEAI.DataContent(Convert.FromBase64String(McpTestServer.Image), "image/png"));
            contents.Add(new MEAI.TextContent(" second after the image"));
        }
    }
}
