using System.Text;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Cloud;
using Everywhere.Chat.Plugins.BuiltIn;
using Everywhere.Chat.Plugins.BuiltIn.FileSystem;
using Everywhere.Configuration;
using Everywhere.Harness;
using Everywhere.Prompting;
using Everywhere.Prompting.Documents;
using Everywhere.Storage;
using Everywhere.Web;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NSubstitute;

namespace Everywhere.Core.Tests.Harness;

[TestFixture]
public sealed class ToolOutputWriterTests
{
    private string _workspaceRoot = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _workspaceRoot = Path.Combine(Path.GetTempPath(), $"everywhere-spill-{Guid.NewGuid():N}");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_workspaceRoot))
        {
            Directory.Delete(_workspaceRoot, recursive: true);
        }
    }

    [TestCase(0, 8000, 10000)]
    [TestCase(8192, 4096, 4096)]
    [TestCase(16384, 8000, 8192)]
    [TestCase(18000, 8000, 9000)]
    [TestCase(32000, 8000, 10000)]
    public void ForContext_WhenWindowSizeVaries_LimitsBothPreviewAndThreshold(int context, int preview, int threshold)
    {
        var options = ToolOutputSpillOptions.Default.ForContext(context);

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(options.MaxInlineTokens, Is.EqualTo(preview));
        Assert.That(options.GetSpillThresholdTokens(), Is.EqualTo(threshold));
    }

    [Test]
    public async Task Write_WithinHysteresisBand_RemainsInMemoryWithoutCreatingWorkspaceDirectory()
    {
        await using var writer = new ToolOutputWriter(
            _workspaceRoot,
            "hysteresis test",
            "hysteresis.log",
            new ToolOutputSpillOptions
            {
                MaxInlineTokens = 80,
                SpillThresholdTokens = 100
            });

        // Write ~90 tokens (between MaxInlineTokens=80 and SpillThresholdTokens=100).
        for (var i = 0; i < 45; i++)
        {
            writer.Write($"word{i:D2} ");
        }

        Assert.That(writer.IsSpilled, Is.False);
        Assert.That(writer.TryGetSpillSnapshot(out _), Is.False);

        var block = await writer.CompleteBlockAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(_workspaceRoot), Is.False);
            Assert.That(block, Is.TypeOf<ToolContentBlock.Text>());
        }
    }

    [Test]
    public async Task CompleteBlockAsync_WhenLastChunkCrossesThreshold_SpillsTheEntireStream()
    {
        await using var writer = new ToolOutputWriter(_workspaceRoot, "terminal", "terminal.log", ToolOutputSpillOptions.Tail);
        var body = string.Concat(Enumerable.Repeat(" sample", 10000));
        const string status = "\nExit code: 0";
        writer.Write(body);
        writer.Write(status);

        var block = await writer.CompleteBlockAsync();
        var spill = block as ToolContentBlock.SpillOutput ?? throw new AssertionException("Missing terminal log.");
        var preview = ToolOutputWriter.FormatSpillBlock(spill, _workspaceRoot);
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(await File.ReadAllTextAsync(Path.Combine(_workspaceRoot, spill.RelativePath)), Is.EqualTo(body + status));
        Assert.That(preview, Does.EndWith(status));
        Assert.That(TokenHelper.EstimateTokenCount(preview), Is.LessThanOrEqualTo(ToolOutputWriter.DefaultMaxInlineTokens));
    }

    [Test]
    public async Task Write_WithUnlimitedOptions_NeverSpillsAndNeverCreatesWorkspaceDirectory()
    {
        await using var writer = new ToolOutputWriter(
            _workspaceRoot,
            "unlimited log",
            "unlimited.log",
            ToolOutputSpillOptions.Unlimited);

        var expectedBuilder = new StringBuilder();
        for (var i = 0; i < 6000; i++)
        {
            var chunk = $"token_{i:D5} ";
            expectedBuilder.Append(chunk);
            writer.Write(chunk);
        }

        Assert.That(writer.IsSpilled, Is.False);
        Assert.That(writer.TryGetSpillSnapshot(out _), Is.False);

        var block = await writer.CompleteBlockAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(_workspaceRoot), Is.False);
            Assert.That(block, Is.TypeOf<ToolContentBlock.Text>());
            Assert.That(((ToolContentBlock.Text)block).Value, Is.EqualTo(expectedBuilder.ToString()));
        }
    }

    [Test]
    public async Task Write_ExceedingThreshold_CreatesSpillFileAndPreservesFullContent()
    {
        await using var writer = new ToolOutputWriter(
            _workspaceRoot,
            "streaming log",
            "sub/dir/build?.log",
            new ToolOutputSpillOptions
            {
                // Leave room for both ends even when the temporary path is long.
                MaxInlineTokens = 160,
                SpillThresholdTokens = 200,
                RetentionMode = ToolOutputRetentionMode.HeadAndTail
            });

        var expectedBuilder = new StringBuilder();
        for (var i = 0; i < 200; i++)
        {
            var chunk = $"line-{i:D4}: alpha beta gamma delta\n";
            expectedBuilder.Append(chunk);
            writer.Write(chunk);
        }

        Assert.That(writer.IsSpilled, Is.True);
        Assert.That(writer.TryGetSpillSnapshot(out var liveSnapshot), Is.True);
        Assert.That(liveSnapshot, Is.Not.Null);
        Assert.That(liveSnapshot!.RelativePath, Does.StartWith(".outputs/").And.EndWith("build-.log").Or.EndWith("build.log"));

        var block = await writer.CompleteBlockAsync();
        Assert.That(block, Is.TypeOf<ToolContentBlock.SpillOutput>());
        var spill = (ToolContentBlock.SpillOutput)block;

        var diskPath = Path.Combine(_workspaceRoot, spill.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        var onDisk = await File.ReadAllTextAsync(diskPath, new UTF8Encoding(false));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(diskPath), Is.True);
            Assert.That(onDisk, Is.EqualTo(expectedBuilder.ToString()));
            Assert.That(spill.HeadPreview, Does.StartWith("line-0000:"));
            Assert.That(spill.TailPreview, Does.Contain("line-0199:"));
            Assert.That(spill.TotalChars, Is.EqualTo(expectedBuilder.Length));
            var preview = ToolOutputWriter.FormatSpillBlock(spill, _workspaceRoot);
            Assert.That(TokenHelper.EstimateTokenCount(preview), Is.LessThanOrEqualTo(160));
        }
    }

    [Test]
    public async Task Write_TailModeAndSingleCharWrites_RetainsTailOnlyAndAllowsSurrogateBoundaries()
    {
        await using var writer = new ToolOutputWriter(
            _workspaceRoot,
            "terminal stream",
            "terminal.log",
            new ToolOutputSpillOptions
            {
                MaxInlineTokens = 160,
                SpillThresholdTokens = 200,
                RetentionMode = ToolOutputRetentionMode.Tail
            });

        var expected = new StringBuilder();
        for (var i = 0; i < 120; i++)
        {
            var line = $"item-{i:D3} 🚀\n";
            expected.Append(line);
            foreach (var ch in line)
            {
                writer.Write(new ReadOnlySpan<char>(in ch));
            }
        }

        var block = await writer.CompleteBlockAsync();
        Assert.That(block, Is.TypeOf<ToolContentBlock.SpillOutput>());
        var spill = (ToolContentBlock.SpillOutput)block;

        var diskPath = Path.Combine(_workspaceRoot, spill.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        var diskText = await File.ReadAllTextAsync(diskPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(spill.RetentionMode, Is.EqualTo(ToolOutputRetentionMode.Tail));
            Assert.That(spill.HeadPreview, Is.Empty);
            Assert.That(spill.TailPreview, Does.Contain("item-119"));
            var preview = ToolOutputWriter.FormatSpillBlock(spill, _workspaceRoot);
            Assert.That(TokenHelper.EstimateTokenCount(preview), Is.LessThanOrEqualTo(160));
            Assert.That(diskText, Is.EqualTo(expected.ToString()));
            // Verify surrogate integrity on TailPreview.
            Assert.That(char.IsLowSurrogate(spill.TailPreview[0]), Is.False);
            Assert.That(char.IsHighSurrogate(spill.TailPreview[^1]), Is.False);
        }
    }

    [Test]
    public void SpillOutputBlock_RoundTripsThroughMessagePackAndFormatsWithoutExposingWorkspaceInPublicText()
    {
        var spill = new ToolContentBlock.SpillOutput(
            ".outputs/12345678-search.txt",
            "search results",
            "first lines",
            "last lines",
            25000,
            12000,
            ToolOutputRetentionMode.HeadAndTail);
        var result = new ToolContentResult
        {
            Blocks = [spill],
            IsError = false
        };

        var bytes = MessagePackSerializer.Serialize(result);
        var roundTripped = MessagePackSerializer.Deserialize<ToolContentResult>(bytes);
        var formattedPrivate = ToolOutputWriter.FormatSpillBlock(
            (ToolContentBlock.SpillOutput)roundTripped.Blocks.Single(),
            _workspaceRoot);
        var publicText = roundTripped.GetPublicText([]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(roundTripped.Blocks.Single(), Is.EqualTo(spill));
            Assert.That(formattedPrivate, Does.Contain(_workspaceRoot));
            Assert.That(formattedPrivate, Does.Contain("first lines").And.Contain("last lines"));
            Assert.That(publicText, Does.Not.Contain(_workspaceRoot));
            Assert.That(publicText, Does.Contain(".outputs/12345678-search.txt"));
        }
    }

    [Test]
    public async Task ToolResultCapture_HonorsAutoSpillOptionsPresetsAndOptOut()
    {
        var storage = Substitute.For<IBlobStorage>();
        var largeBuilder = new StringBuilder();
        for (var i = 0; i < 6000; i++)
        {
            largeBuilder.Append($"token_{i:D5} ");
        }

        var largeText = largeBuilder.ToString();
        var mcpRecord = new ToolResultRecord(
            "external_mcp_tool",
            "mcp",
            "call-1",
            new CallToolResult
            {
                Content = [new TextContentBlock { Text = largeText }]
            });
        var capturedMcp = await ToolResultCapture.CaptureAsync(
            mcpRecord,
            storage,
            CancellationToken.None,
            _workspaceRoot,
            ToolOutputSpillOptions.Default);

        Assert.That(capturedMcp.Result, Is.TypeOf<ToolContentResult>());
        var mcpSpill = (ToolContentBlock.SpillOutput)((ToolContentResult)capturedMcp.Result!).Blocks.Single();

        var extractRecord = new ToolResultRecord("web_extract", "web", "call-2", largeText);
        var capturedMarkdown = await ToolResultCapture.CaptureAsync(
            extractRecord,
            storage,
            CancellationToken.None,
            _workspaceRoot,
            ToolOutputSpillOptions.Markdown);
        var mdSpill = (ToolContentBlock.SpillOutput)((ToolContentResult)capturedMarkdown.Result!).Blocks.Single();

        var tailRecord = new ToolResultRecord("custom_tail", "plugin", "call-3", largeText);
        var capturedTail = await ToolResultCapture.CaptureAsync(
            tailRecord,
            storage,
            CancellationToken.None,
            _workspaceRoot,
            ToolOutputSpillOptions.Tail);
        var tailSpill = (ToolContentBlock.SpillOutput)((ToolContentResult)capturedTail.Result!).Blocks.Single();

        var optedOutRecord = new ToolResultRecord("read_file", "file_system", "call-4", new PromptText(largeText));
        var capturedOptOut = await ToolResultCapture.CaptureAsync(
            optedOutRecord,
            storage,
            CancellationToken.None,
            _workspaceRoot,
            spillOptions: ToolOutputSpillOptions.Unlimited);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mcpSpill.RelativePath, Does.EndWith("external_mcp_tool.txt"));
            Assert.That(mcpSpill.HeadPreview, Is.Not.Empty);
            Assert.That(mdSpill.RelativePath, Does.EndWith("web_extract.md"));
            Assert.That(tailSpill.RetentionMode, Is.EqualTo(ToolOutputRetentionMode.Tail));
            Assert.That(tailSpill.HeadPreview, Is.Empty);
            Assert.That(capturedOptOut.Result, Is.SameAs(optedOutRecord.Result));
        }
    }

    [Test]
    public async Task BackgroundJob_LiveSpillVisibility_AppearsOnlyWhenSpilledAndClearsOnCompletion()
    {
        await using var root = new RootChatContext(new ChatData(), null);
        await using var tracker = new ToolOutputTracker(_workspaceRoot);
        var writer = tracker.CreateWriter(
            "live background stream",
            "live.log",
            new ToolOutputSpillOptions
            {
                MaxInlineTokens = 40,
                SpillThresholdTokens = 50
            });
        using var stopCts = new CancellationTokenSource();
        var job = new ChatBackgroundJob(
            "bg-test",
            "execute_in_terminal",
            "echo live",
            root,
            ownerTurn: null,
            sourceMessage: null,
            stopCts,
            tracker);

        writer.Write("short initial output\n");
        Assert.That(job.GetSpilledOutputs(), Is.Empty);

        for (var i = 0; i < 60; i++)
        {
            writer.Write($"background-line-{i:D3}\n");
        }

        var spilled = job.GetSpilledOutputs();
        var summary = ToolOutputWriter.FormatLiveSpillSummaries(spilled, _workspaceRoot);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spilled, Has.Count.EqualTo(1));
            Assert.That(summary, Does.Contain("Active output streams spilled to disk:"));
            Assert.That(summary, Does.Contain("live background stream"));
            Assert.That(summary, Does.Contain(_workspaceRoot));
        }

        job.MarkCompleted(isSuccess: true, output: "done", errorMessage: null);
        Assert.That(job.GetSpilledOutputs(), Is.Empty);
    }

    [Test]
    public async Task LiveSpillSnapshot_FlushesPendingWrites_AndCoalescedFallbackPreservesBlockOrder()
    {
        await using var writer = new ToolOutputWriter(
            _workspaceRoot,
            "live flush probe",
            "live-flush.log",
            new ToolOutputSpillOptions
            {
                MaxInlineTokens = 20,
                SpillThresholdTokens = 30
            });

        writer.Write(string.Concat(Enumerable.Range(0, 30).Select(i => $"init-{i:D2}\n")));
        Assert.That(writer.IsSpilled, Is.True);

        // Append a small chunk below the 16 KB StreamWriter buffer and verify snapshot flushes it to disk.
        writer.Write("tail-chunk-below-buffer\n");
        Assert.That(writer.TryGetSpillSnapshot(out var snapshot), Is.True);
        string onDiskText;
        await using (var readStream = new FileStream(writer.FilePath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var streamReader = new StreamReader(readStream))
        {
            onDiskText = await streamReader.ReadToEndAsync();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(new FileInfo(writer.FilePath!).Length, Is.EqualTo(snapshot!.TotalBytes));
            Assert.That(onDiskText, Does.EndWith("tail-chunk-below-buffer\n"));
        }

        // The two texts with a separator cost 499 tokens. The short link pushes
        // the result over 500. Keep it intact in the preview and in the full file.
        var alpha = string.Concat(Enumerable.Repeat(" alpha", 249));
        var beta = string.Concat(Enumerable.Repeat(" beta", 249));
        const string link = "https://example.com/item";
        var alphaMeta = System.Text.Json.JsonSerializer.SerializeToElement(new { resourceUri = "file:///alpha.txt" });
        var betaMeta = System.Text.Json.JsonSerializer.SerializeToElement(new { resourceUri = "file:///beta.txt" });
        var alphaProps = new Dictionary<string, object?> { ["tag"] = "alpha" };
        var mixedResult = new ToolContentResult
        {
            Blocks =
            [
                new ToolContentBlock.Text(alpha)
                {
                    ProtocolDetails = alphaMeta,
                    Properties = alphaProps
                },
                new ToolContentBlock.File(0),
                new ToolContentBlock.Text(beta)
                {
                    ProtocolDetails = betaMeta
                },
                new ToolContentBlock.Uri(link, "text/plain")
            ]
        };
        var captured = await ToolResultCapture.CaptureAsync(
            new ToolResultRecord("mixed_tool", "plugin", "call-mixed", mixedResult),
            Substitute.For<IBlobStorage>(),
            CancellationToken.None,
            _workspaceRoot,
            new ToolOutputSpillOptions { MaxInlineTokens = 400, SpillThresholdTokens = 500 });
        var capturedRich = (ToolContentResult)captured.Result!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolResultCapture.CountTextTokens(capturedRich, _workspaceRoot), Is.LessThanOrEqualTo(400));
            var reference = capturedRich.Blocks.OfType<ToolContentBlock.SpillOutput>().Single();
            var original = await File.ReadAllTextAsync(Path.Combine(_workspaceRoot, reference.RelativePath));
            Assert.That(TokenHelper.EstimateTokenCount($"{alpha}\n{beta}"), Is.EqualTo(499));
            Assert.That(original, Is.EqualTo($"{alpha}\n{beta}\n{link}"));
            var blocks = capturedRich.Blocks.Where(block => block is not ToolContentBlock.SpillOutput).ToArray();
            Assert.That(blocks, Has.Length.EqualTo(4));
            Assert.That(blocks[0].ProtocolDetails?.GetProperty("resourceUri").GetString(), Is.EqualTo("file:///alpha.txt"));
            Assert.That(blocks[0].Properties?["tag"], Is.EqualTo("alpha"));
            Assert.That(blocks[1], Is.SameAs(mixedResult.Blocks[1]));
            Assert.That(blocks[2].ProtocolDetails?.GetProperty("resourceUri").GetString(), Is.EqualTo("file:///beta.txt"));
            Assert.That(blocks[3], Is.SameAs(mixedResult.Blocks[3]));
        }
    }

    [TestCase(new[] { 100, 7000 }, 8000, new[] { 100, 7000 })]
    [TestCase(new[] { 9000, 100, 6000, 300 }, 8000, new[] { 3800, 100, 3800, 300 })]
    [TestCase(new[] { 9000, 100, 6000, 301 }, 8000, new[] { 3800, 100, 3799, 301 })]
    [TestCase(new[] { 0, 100, 80, 10 }, 2, new[] { 0, 1, 1, 0 })]
    public void Allocate_WhenDemandsDiffer_SharesUnusedTokensInOriginalOrder(int[] lengths, int budget, int[] expected)
    {
        var original = (int[])lengths.Clone();
        var allocations = ToolOutputBudget.Allocate(lengths, budget);

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(allocations, Is.EqualTo(expected));
        Assert.That(lengths, Is.EqualTo(original));
    }

    [Test]
    public void Allocate_WhenManyOutputsExceedTheBudget_DoesNotReserveAMinimumPerOutput()
    {
        // A 512-token minimum would grant 10,240 tokens in an 8,000-token batch.
        var lengths = Enumerable.Repeat(9000, 20).ToArray();
        Assert.That(ToolOutputBudget.Allocate(lengths, 8000), Is.All.EqualTo(400));
    }

    [Test]
    public async Task ApplyFallbackSpillAsync_WhenTerminalAlreadySpilled_ShortensOnlyThePreview()
    {
        var spill = new ToolContentBlock.SpillOutput(
            ".outputs/terminal.log",
            "terminal",
            string.Empty,
            string.Concat(Enumerable.Repeat(" sample", 800)) + " Exit code: 0",
            9000,
            9000,
            ToolOutputRetentionMode.Tail);
        var result = new ToolContentResult
        {
            Blocks = [spill, new ToolContentBlock.File(0), new ToolContentBlock.Text("ok")]
        };

        var adjusted = await ToolResultCapture.ApplyFallbackSpillAsync(
            result,
            _workspaceRoot,
            "execute_in_terminal",
            new ToolOutputSpillOptions { MaxInlineTokens = 400, SpillThresholdTokens = 400 },
            CancellationToken.None);

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(ToolResultCapture.CountTextTokens(adjusted, _workspaceRoot), Is.InRange(395, 400));
        var resized = (ToolContentBlock.SpillOutput)adjusted.Blocks[0];
        Assert.That(resized, Is.EqualTo(spill with { TailPreview = resized.TailPreview }));
        Assert.That(resized.TailPreview, Does.EndWith(" Exit code: 0"));
        Assert.That(adjusted.Blocks[1], Is.SameAs(result.Blocks[1]));
        Assert.That(adjusted.Blocks[2], Is.SameAs(result.Blocks[2]));
        Assert.That(Directory.Exists(_workspaceRoot), Is.False);
    }

    [Test]
    public async Task FallbackSpill_WhenTheReferenceWouldBeLonger_KeepsTheOriginalText()
    {
        var text = string.Concat(Enumerable.Repeat(" sample", 10));
        var block = await ToolResultCapture.TrySpillTextAsync(
            text,
            _workspaceRoot,
            "search_files",
            new ToolOutputSpillOptions { MaxInlineTokens = 5 },
            CancellationToken.None);

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(block, Is.Null);
        Assert.That(Directory.Exists(_workspaceRoot), Is.False);
    }

    [Test]
    public async Task FallbackSpill_WhenOutputDirectoryIsBlocked_KeepsTheBoundedPreview()
    {
        Directory.CreateDirectory(_workspaceRoot);
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, ToolOutputWriter.OutputDirectoryName), "not a directory");
        var text = string.Concat(Enumerable.Repeat(" sample", 1000));
        var result = new ToolContentResult { Blocks = [new ToolContentBlock.Text(text)] };

        var adjusted = await ToolResultCapture.ApplyFallbackSpillAsync(
            result,
            _workspaceRoot,
            "search_files",
            new ToolOutputSpillOptions { MaxInlineTokens = 40 },
            CancellationToken.None);

        var preview = (ToolContentBlock.Text)adjusted.Blocks.Single();
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(preview.Value, Does.Contain("chars omitted").And.Length.LessThan(text.Length));
        Assert.That(TokenHelper.EstimateTokenCount(preview.Value), Is.LessThanOrEqualTo(40));
    }

    [Test]
    public async Task FallbackSpill_WhenSeveralBlocksAreOversized_UsesOneFileAndPreservesTheirMetadata()
    {
        var largeMeta = System.Text.Json.JsonSerializer.SerializeToElement(new { resourceUri = "file:///large.txt" });
        var moderateProps = new Dictionary<string, object?> { ["part"] = "second" };
        var result = new ToolContentResult
        {
            Blocks =
            [
                new ToolContentBlock.Text("ok"),
                new ToolContentBlock.Text(string.Concat(Enumerable.Range(0, 40).Select(i => $"large{i:D2} ")))
                {
                    ProtocolDetails = largeMeta
                },
                new ToolContentBlock.File(0),
                new ToolContentBlock.Text(string.Concat(Enumerable.Range(0, 15).Select(i => $"modA{i:D2} ")))
                {
                    Properties = moderateProps
                },
                new ToolContentBlock.Text(string.Concat(Enumerable.Range(0, 15).Select(i => $"modB{i:D2} ")))
            ]
        };

        var captured = await ToolResultCapture.CaptureAsync(
            new ToolResultRecord("mcp_multi_tool", "mcp", "call-waterfill", result),
            Substitute.For<IBlobStorage>(),
            CancellationToken.None,
            _workspaceRoot,
            new ToolOutputSpillOptions { MaxInlineTokens = 120, SpillThresholdTokens = 150 });

        var rich = (ToolContentResult)captured.Result!;
        var spill = rich.Blocks.OfType<ToolContentBlock.SpillOutput>().Single();
        var blocks = rich.Blocks.Where(block => block is not ToolContentBlock.SpillOutput).ToArray();
        var content = await File.ReadAllTextAsync(Path.Combine(_workspaceRoot, spill.RelativePath));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(content, Is.EqualTo(string.Join('\n', result.Blocks.OfType<ToolContentBlock.Text>().Select(text => text.Value))));
            Assert.That(blocks, Has.Length.EqualTo(5));
            Assert.That(blocks[0], Is.SameAs(result.Blocks[0]));
            Assert.That(((ToolContentBlock.Text)blocks[1]).Value, Does.Contain("…"));
            Assert.That(ToolResultCapture.CountTextTokens(rich, _workspaceRoot), Is.LessThanOrEqualTo(120));
            Assert.That(blocks[1].ProtocolDetails?.GetProperty("resourceUri").GetString(), Is.EqualTo("file:///large.txt"));
            Assert.That(blocks[2], Is.SameAs(result.Blocks[2]));
            Assert.That(blocks[3].Properties?["part"], Is.EqualTo("second"));
        }
    }

    [Test]
    public void BuiltInPlugins_ConfigureAutoSpillOptions_ConsistentWithContracts()
    {
        var settings = new Settings(new ServiceCollection().BuildServiceProvider());
        var registry = new WebSearchEngineRegistry(settings);
        using var fileSystem = new FileSystemPlugin(
            settings,
            new FileHandlerContextFactory([]),
            NullLogger<FileSystemPlugin>.Instance);
        using var web = new WebPlugin(
            settings,
            registry,
            Substitute.For<IWebBrowserHost>(),
            Substitute.For<IHttpClientFactory>(),
            NullLogger<WebPlugin>.Instance);
        using var essential = new EssentialPlugin(
            settings,
            new AssistantSpecializationResolver(
                new AssistantCatalog(
                    Substitute.For<IPresetModelProvider>(),
                    Substitute.For<IOfficialModelProvider>(),
                    new Everywhere.Authentication.AuthenticationProviderRegistry()),
                settings),
            Substitute.For<IBlobStorage>());
        using var office = new OfficeCLIPlugin(NullLogger<OfficeCLIPlugin>.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                fileSystem.GetChatFunctions().Single(f => f.Name == "read_file").OutputSpillOptions,
                Is.SameAs(ToolOutputSpillOptions.Unlimited));
            Assert.That(
                fileSystem.GetChatFunctions().Single(f => f.Name == "search_files").OutputSpillOptions,
                Is.SameAs(ToolOutputSpillOptions.Default));
            Assert.That(
                fileSystem.GetChatFunctions().Single(f => f.Name == "apply_patch").OutputSpillOptions,
                Is.SameAs(ToolOutputSpillOptions.Default));
            Assert.That(
                web.GetChatFunctions().Single(f => f.Name == "web_search").OutputSpillOptions,
                Is.SameAs(ToolOutputSpillOptions.Default));
            Assert.That(
                web.GetChatFunctions().Single(f => f.Name == "web_extract").OutputSpillOptions,
                Is.SameAs(ToolOutputSpillOptions.Markdown));
            Assert.That(
                essential.GetChatFunctions().Single(f => f.Name == "manage_background_jobs").OutputSpillOptions,
                Is.SameAs(ToolOutputSpillOptions.Unlimited));
            Assert.That(
                office.GetChatFunctions().Single(f => f.Name == "officecli").OutputSpillOptions,
                Is.SameAs(ToolOutputSpillOptions.Default));
        }
    }

    [Test]
    public async Task ToolResultCapture_StructuredContent_UsedOnlyAsFallbackWhenNoTextBlocksAndSpilledWhenOversized()
    {
        var storage = Substitute.For<IBlobStorage>();
        var spillOptions = new ToolOutputSpillOptions
        {
            MaxInlineTokens = 40,
            SpillThresholdTokens = 50
        };
        var largeJsonElement = System.Text.Json.JsonSerializer.SerializeToElement(
            new
            {
                items = Enumerable.Range(0, 40).Select(static i => $"oversized-structured-{i:D2}").ToArray()
            });

        // 1. When text blocks exist, structuredContent is retained privately on ToolContentResult
        //    and does not duplicate or bloat model-facing history.
        var duplicateResult = await ToolResultCapture.CaptureAsync(
            new ToolResultRecord(
                "mcp_tool",
                "mcp",
                "call-dup",
                new CallToolResult
                {
                    Content = [new TextContentBlock { Text = "short summary" }],
                    StructuredContent = largeJsonElement
                }),
            storage,
            CancellationToken.None,
            _workspaceRoot,
            spillOptions);

        var duplicateRich = (ToolContentResult)duplicateResult.Result!;
        using var assistant = new AssistantChatMessage();
        var toolMessage = new FunctionCallChatMessage(default, null);
        toolMessage.AddCall(new ToolCallRecord("mcp_tool", "mcp", "call-dup", new Dictionary<string, object?>()));
        toolMessage.AddResult(duplicateResult);
        assistant.AddSpan(new AssistantChatMessageFunctionCallSpan(toolMessage));

        var modelInput = await ChatHistoryBuilder.CaptureModelInputAsync(
            Substitute.For<IPromptRenderer>(),
            string.Empty,
            [new UserChatMessage("run", []), assistant],
            Modalities.Text,
            null,
            supportsToolResultBlocks: true,
            cancellationToken: CancellationToken.None);

        var toolResultText = string.Join(
            "\n",
            modelInput.History
                .SelectMany(static message => message.Contents)
                .OfType<Microsoft.Extensions.AI.FunctionResultContent>()
                .Select(static result => result.Result switch
                {
                    IReadOnlyList<Microsoft.Extensions.AI.AIContent> parts =>
                        string.Join("\n", parts.OfType<Microsoft.Extensions.AI.TextContent>().Select(static p => p.Text)),
                    _ => result.Result?.ToString() ?? string.Empty
                }));

        // 2. When content has no text blocks, structuredContent acts as a Codex-style fallback and is spilled when oversized.
        var fallbackResult = await ToolResultCapture.CaptureAsync(
            new ToolResultRecord(
                "mcp_structured_only",
                "mcp",
                "call-fallback",
                new CallToolResult
                {
                    Content = [],
                    StructuredContent = largeJsonElement
                }),
            storage,
            CancellationToken.None,
            _workspaceRoot,
            spillOptions);

        var fallbackRich = (ToolContentResult)fallbackResult.Result!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(duplicateRich.Blocks, Has.Length.EqualTo(1));
            Assert.That(duplicateRich.Blocks[0], Is.TypeOf<ToolContentBlock.Text>());
            Assert.That(duplicateRich.StructuredContent.HasValue, Is.True);
            Assert.That(toolResultText, Does.Contain("short summary"));
            Assert.That(toolResultText, Does.Not.Contain("oversized-structured-"));
            Assert.That(duplicateRich.FormatNotificationText([]), Does.Not.Contain("oversized-structured-"));

            Assert.That(fallbackRich.Blocks, Has.Length.EqualTo(1));
            Assert.That(fallbackRich.Blocks[0], Is.TypeOf<ToolContentBlock.SpillOutput>());
            Assert.That(fallbackRich.StructuredContent.HasValue, Is.True);
        }
    }
}
