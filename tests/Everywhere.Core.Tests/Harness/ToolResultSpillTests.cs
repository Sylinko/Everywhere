using System.Text.Json.Nodes;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Database;
using Everywhere.Harness;
using Everywhere.Prompting;
using Everywhere.Storage;
using MessagePack;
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
    public async Task CaptureAsync_WhenMcpTextIsBlank_UsesStructuredContentOnce()
    {
        var body = System.Text.Json.JsonSerializer.SerializeToElement(new { count = 12 });
        var result = new CallToolResult
        {
            Content = [new TextContentBlock { Text = " " }],
            StructuredContent = body
        };
        var captured = await CaptureAsync(result, Substitute.For<IBlobStorage>());
        var output = captured.Result as ToolContentResult ?? throw new AssertionException("Missing MCP result.");
        Assert.That(output.GetPublicText(captured.Files).Trim(), Is.EqualTo(body.GetRawText()));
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
        var preview = await GetModelResultAsync(captured, supportsToolResultBlocks: false) as string
            ?? throw new AssertionException("Missing model text.");
        var path = Directory.GetFiles(Path.Combine(_workspace, ToolOutputWriter.OutputDirectoryName)).Single();
        var stored = MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(captured));

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(await File.ReadAllLinesAsync(path), Is.EqualTo(links.Select(link => link.Uri)));
        Assert.That(stored, Does.Not.Contain("private-name-"));
        Assert.That(preview, Does.Contain(Path.GetFileName(path)).And.Not.Contain("private-name-"));
        Assert.That(TokenHelper.EstimateTokenCount(preview), Is.LessThanOrEqualTo(MaxInlineTokens));
    }

    [Test]
    public async Task ApplyFallbackSpillAsync_WhenLinksAndJsonShareASmallerBatchBudget_KeepsTheImageLinkAndTheOriginalFile()
    {
        const int batchShare = 180;
        var address = "https://docs.example.org/" + string.Concat(Enumerable.Repeat("section-", 100));
        var link = new ToolContentBlock.Uri(address, "text/plain");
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
        Assert.That(resized.Blocks[2], Is.TypeOf<ToolContentBlock.Text>());
        Assert.That(parts[2], Is.TypeOf<MEAI.TextContent>());
        Assert.That((parts[3] as MEAI.TextContent)?.Text, Is.EqualTo(image.Address));
        Assert.That(parts[4], Is.TypeOf<MEAI.TextContent>());
        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo($"Start\n{address}\n{image.Address}\n{json.Value.GetRawText()}\nEnd"));
    }

    [Test]
    public async Task CaptureAsync_WhenAnImageSeparatesLargeMcpBlocks_KeepsItsLocalReferenceBetweenCaptions()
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
            Meta = new JsonObject { ["trace"] = "private-result" },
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
        var stored = MessagePackSerializer.Serialize(captured);
        var spill = Directory.GetFiles(Path.Combine(_workspace, ToolOutputWriter.OutputDirectoryName)).Single();
        var parts = await GetModelResultAsync(captured, supportsToolResultBlocks: true) as ModelToolContent
            ?? throw new AssertionException("Missing multimodal tool content.");
        var reference = parts.OfType<MEAI.TextContent>().Single(part => part.Text.Contains(path));
        var imageIndex = parts.IndexOf(reference);
        var head = string.Join("\n", parts.Take(imageIndex).OfType<MEAI.TextContent>().Select(part => part.Text));
        var tail = string.Join("\n", parts.Skip(imageIndex + 1).OfType<MEAI.TextContent>().Select(part => part.Text));

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(await File.ReadAllTextAsync(spill), Is.EqualTo($"{before}\n{reference.Text}\n{after}"));
        Assert.That(captured.Files[file.Index].Attachment.FilePath, Is.EqualTo(path));
        Assert.That(MessagePackSerializer.ConvertToJson(stored), Does.Not.Contain("private-").And.Not.Contain("screenshot.png"));
        Assert.That(output.GetPublicText(captured.Files), Does.Not.Contain(path));
        Assert.That(parts, Has.All.TypeOf<MEAI.TextContent>());
        Assert.That(reference.Text, Does.Contain("view_image").And.Contain("image/png"));
        Assert.That(head, Does.Contain("Before the screenshot").And.Contain("…").And.Not.Contain("private-"));
        Assert.That(tail, Does.Contain("after the screenshot").And.Contain("…").And.Not.Contain("private-"));
        var preview = $"{head}\n{reference.Text}\n{tail}";
        Assert.That(TokenHelper.EstimateTokenCount(preview), Is.LessThanOrEqualTo(MaxInlineTokens));

        var restored = MessagePackSerializer.Deserialize<ToolResultRecord>(stored);
        var missing = await GetModelResultAsync(restored, supportsToolResultBlocks: false);
        Assert.That(missing, Does.Contain("unavailable on this device").And.Not.Contain(path));
        var newPath = Path.Combine(_workspace, "synced.png");
        restored.Files.Single().Attachment.FilePath = newPath;
        var synced = await GetModelResultAsync(restored, supportsToolResultBlocks: false);
        Assert.That(synced, Does.Contain(newPath).And.Contain("view_image").And.Not.Contain(path));
    }

    [Test]
    public async Task CaptureAsync_WhenMcpReferencesAloneExceedTheBudget_SpillsCompletePathsOnce()
    {
        var path = Path.Combine(_workspace, "snapshot.png");
        var file = new ToolResultFile("snapshot", "image/png") { Attachment = { FilePath = path } };
        var result = new ToolContentResult
        {
            Blocks = [.. Enumerable.Repeat(new ToolContentBlock.File(0), 90)]
        };
        var source = new ToolResultRecord("lookup", $"mcp.{Guid.NewGuid()}", "call-1", result) { Files = [file] };
        var captured = await ToolResultCapture.CaptureAsync(
            source,
            Substitute.For<IBlobStorage>(),
            CancellationToken.None,
            _workspace,
            new ToolOutputSpillOptions { MaxInlineTokens = MaxInlineTokens });
        var spill = Directory.GetFiles(Path.Combine(_workspace, ToolOutputWriter.OutputDirectoryName)).Single();
        var preview = await GetModelResultAsync(captured, supportsToolResultBlocks: false) as string
            ?? throw new AssertionException("Missing tool preview.");

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(await File.ReadAllLinesAsync(spill), Has.Length.EqualTo(90).And.All.Contain(path));
        Assert.That(preview, Does.Contain(Path.GetFileName(spill)));
        Assert.That(TokenHelper.EstimateTokenCount(preview), Is.LessThanOrEqualTo(MaxInlineTokens));
        Assert.That(MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(captured)), Does.Not.Contain("snapshot.png"));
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
