using System.Text.Json.Nodes;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Database;
using Everywhere.Harness;
using Everywhere.Prompting;
using Everywhere.Storage;
using ModelContextProtocol.Protocol;
using NSubstitute;
using MEAI = Microsoft.Extensions.AI;

namespace Everywhere.Core.Tests.Harness;

public sealed class ToolResultSpillTests
{
    private const int MaxInlineTokens = 800;

    private string _workspace = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _workspace = Directory.CreateTempSubdirectory("everywhere-spill-").FullName;
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_workspace, recursive: true);
    }

    [Test]
    public async Task CaptureAsync_WhenManySmallMcpBlocksExceedTheBudget_SpillsOnceAndBudgetsTheNotice()
    {
        // Individual search hits are small. One file notice per hit can cost more than the entire result.
        var body = string.Concat(Enumerable.Repeat(" sample", 41));
        var hits = Enumerable.Range(1, 100).Select(index => $"Hit {index}:{body}").ToArray();
        var result = new CallToolResult
        {
            Content = [.. hits.Select(hit => new TextContentBlock { Text = hit })]
        };

        var captured = await CaptureAsync(result, Substitute.For<IBlobStorage>());
        var output = captured.Result as ToolContentResult ?? throw new AssertionException("Missing MCP result.");
        var preview = output.FormatNotificationText(captured.Files, _workspace);
        var path = Directory.GetFiles(Path.Combine(_workspace, ToolOutputWriter.OutputDirectoryName)).Single();

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(await File.ReadAllLinesAsync(path), Is.EqualTo(hits));
        Assert.That(preview, Does.Contain(Path.GetFileName(path)).And.Contain("Hit 1:").And.Contain("Hit 100:"));
        Assert.That(TokenHelper.EstimateTokenCount(preview), Is.LessThanOrEqualTo(MaxInlineTokens));
    }

    [Test]
    public async Task CaptureAsync_WhenMcpReturnsOnlyResourceLinks_BoundsTheModelTextAndSavesEveryAddress()
    {
        var suffix = string.Concat(Enumerable.Repeat("article-section-", 24));
        var links = Enumerable.Range(1, 20).Select(index => new ResourceLinkBlock
        {
            Uri = $"https://docs.example.org/page/{index}/{suffix}",
            Name = $"private-name-{index}",
            MimeType = "text/plain"
        }).ToArray();
        var captured = await CaptureAsync(new CallToolResult { Content = [.. links] }, Substitute.For<IBlobStorage>());
        var output = captured.Result as ToolContentResult ?? throw new AssertionException("Missing resource links.");
        var preview = await GetModelResultAsync(captured, supportsToolResultBlocks: false) as string
            ?? throw new AssertionException("Missing model text.");
        var path = Directory.GetFiles(Path.Combine(_workspace, ToolOutputWriter.OutputDirectoryName)).Single();
        var names = output.Blocks.OfType<ToolContentBlock.Text>().Select(block => block.ProtocolDetails?.GetProperty("name").GetString());

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(await File.ReadAllLinesAsync(path), Is.EqualTo(links.Select(link => link.Uri)));
        Assert.That(names, Is.EqualTo(links.Select(link => link.Name)));
        Assert.That(preview, Does.Contain(Path.GetFileName(path)).And.Not.Contain("private-name-"));
        Assert.That(TokenHelper.EstimateTokenCount(preview), Is.LessThanOrEqualTo(MaxInlineTokens));
    }

    [Test]
    public async Task ApplyFallbackSpillAsync_WhenLinksAndJsonShareASmallerBatchBudget_KeepsTheImageAndTheOriginalFile()
    {
        const int batchShare = 180;
        var address = "https://docs.example.org/" + string.Concat(Enumerable.Repeat("section-", 100));
        var link = new ToolContentBlock.Uri(address, "text/plain")
        {
            Properties = new Dictionary<string, object?> { ["source"] = "private" }
        };
        var image = new ToolContentBlock.Uri("https://docs.example.org/figure.png", "image/png");
        var report = string.Concat(Enumerable.Repeat(" sample", 1300));
        var json = new ToolContentBlock.Json(System.Text.Json.JsonSerializer.SerializeToElement(new { report }));
        var original = new ToolContentResult
        {
            Blocks = [new ToolContentBlock.Text("Start"), link, image, json, new ToolContentBlock.Text("End")]
        };

        var first = await ToolResultCapture.ApplyFallbackSpillAsync(
            original,
            _workspace,
            "search",
            new ToolOutputSpillOptions { MaxInlineTokens = MaxInlineTokens },
            CancellationToken.None);
        var resized = await ToolResultCapture.ApplyFallbackSpillAsync(
            first,
            _workspace,
            "search",
            new ToolOutputSpillOptions { MaxInlineTokens = batchShare, SpillThresholdTokens = batchShare },
            CancellationToken.None);
        var record = new ToolResultRecord("search", "mcp", "call-1", resized);
        var parts = await GetModelResultAsync(record, supportsToolResultBlocks: true) as ModelToolContent
            ?? throw new AssertionException("Missing multimodal tool content.");
        var path = Directory.GetFiles(Path.Combine(_workspace, ToolOutputWriter.OutputDirectoryName)).Single();

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(first.Blocks, Does.Contain(link));
        Assert.That(ToolResultCapture.CountTextTokens(first, _workspace), Is.LessThanOrEqualTo(MaxInlineTokens));
        Assert.That(ToolResultCapture.CountTextTokens(resized, _workspace), Is.LessThanOrEqualTo(batchShare));
        Assert.That(resized.Blocks[2].Properties?["source"], Is.EqualTo("private"));
        Assert.That(parts[2], Is.TypeOf<MEAI.TextContent>());
        Assert.That(parts[3], Is.TypeOf<MEAI.UriContent>());
        Assert.That(parts[4], Is.TypeOf<MEAI.TextContent>());
        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo($"Start\n{address}\n{image.Address}\n{json.Value.GetRawText()}\nEnd"));
    }

    [Test]
    public async Task CaptureAsync_WhenAnImageSeparatesLargeMcpBlocks_PreservesTheImagePositionAndBlockMetadata()
    {
        var image = Convert.FromBase64String(McpTestServer.Image);
        var path = Path.Combine(_workspace, "screenshot.png");
        await File.WriteAllBytesAsync(path, image);
        var storage = Substitute.For<IBlobStorage>();
        storage.StorageBlobAsync(Arg.Any<Stream>(), "image/png", null, Arg.Any<CancellationToken>())
            .Returns(new BlobEntity
            {
                Sha256 = "screenshot",
                LocalPath = path,
                MimeType = "image/png",
                Size = image.Length,
                CreatedAt = DateTimeOffset.UtcNow
            });

        var before = "Before the screenshot" + string.Concat(Enumerable.Repeat(" first", 700));
        var after = string.Concat(Enumerable.Repeat(" second", 700)) + " after the screenshot";
        var result = new CallToolResult
        {
            Content =
            [
                new TextContentBlock { Text = before, Meta = new JsonObject { ["source"] = "private-first" } },
                ImageContentBlock.FromBytes(image, "image/png"),
                new TextContentBlock { Text = after, Meta = new JsonObject { ["source"] = "private-second" } }
            ]
        };

        var captured = await CaptureAsync(result, storage);
        var output = captured.Result as ToolContentResult ?? throw new AssertionException("Missing MCP result.");
        var file = output.Blocks.OfType<ToolContentBlock.File>().Single();
        var sources = output.Blocks
            .Where(block => block.ProtocolDetails.HasValue)
            .Select(block => block.ProtocolDetails?.GetProperty("_meta").GetProperty("source").GetString());
        var spill = Directory.GetFiles(Path.Combine(_workspace, ToolOutputWriter.OutputDirectoryName)).Single();
        var parts = await GetModelResultAsync(captured, supportsToolResultBlocks: true) as ModelToolContent
            ?? throw new AssertionException("Missing multimodal tool content.");
        var data = parts.OfType<MEAI.DataContent>().Single();
        var imageIndex = parts.IndexOf(data);
        var head = string.Join("\n", parts.Take(imageIndex).OfType<MEAI.TextContent>().Select(part => part.Text));
        var tail = string.Join("\n", parts.Skip(imageIndex + 1).OfType<MEAI.TextContent>().Select(part => part.Text));

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(await File.ReadAllTextAsync(spill), Does.Contain(before).And.Contain(after));
        Assert.That(captured.Files[file.Index].Attachment.FilePath, Is.EqualTo(path));
        Assert.That(sources, Is.EqualTo(["private-first", "private-second"]));
        Assert.That(data.Data.ToArray(), Is.EqualTo(image));
        Assert.That(head, Does.Contain("Before the screenshot").And.Contain("…").And.Not.Contain("private-"));
        Assert.That(tail, Does.Contain("after the screenshot").And.Contain("…").And.Not.Contain("private-"));
        Assert.That(TokenHelper.EstimateTokenCount(head + "\n" + tail), Is.LessThanOrEqualTo(MaxInlineTokens));
    }

    private async Task<ToolResultRecord> CaptureAsync(CallToolResult result, IBlobStorage storage)
    {
        return await ToolResultCapture.CaptureAsync(
            new ToolResultRecord("search", "mcp", "call-1", result),
            storage,
            CancellationToken.None,
            _workspace,
            new ToolOutputSpillOptions { MaxInlineTokens = MaxInlineTokens });
    }

    private static async Task<object?> GetModelResultAsync(ToolResultRecord record, bool supportsToolResultBlocks)
    {
        using var assistant = new AssistantChatMessage();
        var tool = new FunctionCallChatMessage(default, null);
        tool.AddCall(new ToolCallRecord("search", "mcp", record.CallId, null));
        tool.AddResult(record);
        assistant.AddSpan(new AssistantChatMessageFunctionCallSpan(tool));

        var input = await ChatHistoryBuilder.CaptureModelInputAsync(
            Substitute.For<IPromptRenderer>(),
            string.Empty,
            [new UserChatMessage("Search", []), assistant],
            Modalities.Text | Modalities.Image,
            offloadedImages: null,
            supportsToolResultBlocks: supportsToolResultBlocks);

        var result = input.History.SelectMany(message => message.Contents).OfType<MEAI.FunctionResultContent>().Single();
        return result.Result;
    }
}
