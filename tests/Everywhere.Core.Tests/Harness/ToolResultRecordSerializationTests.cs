using System.Text.Json;
using Everywhere.Harness;
using Everywhere.Prompting.Documents;
using Everywhere.Storage;
using MessagePack;
using NSubstitute;

namespace Everywhere.Core.Tests.Harness;

public sealed class ToolResultRecordSerializationTests
{
    [Test]
    public void Deserialize_WhenLegacyMcpTextIsBlank_RecoversStructuredBodyOnlyOnce()
    {
        var bytes = MessagePackSerializer.ConvertFromJson("""
            [[[0, " "]], "{\"summary\":\"the only answer\"}", false, null]
            """);
        var rich = MessagePackSerializer.Deserialize<ToolContentResult>(bytes);
        var replay = MessagePackSerializer.Deserialize<ToolContentResult>(MessagePackSerializer.Serialize(rich));

        Assert.That(replay.GetPublicText([]).Trim(), Is.EqualTo("""{"summary":"the only answer"}"""));
    }

    [Test]
    public void Deserialize_WhenLegacyMcpResultHasProtocolFields_PreservesTheOutcomeAndDropsPrivateCopies()
    {
        // Old v2 payloads stored structured content and protocol metadata at keys 1 and 3,
        // and could append details and typed properties to each block.
        var bytes = MessagePackSerializer.ConvertFromJson("""
            ["call-1", "mcp", "search", [5, [
                [
                    [0, "before", "{\"source\":\"private-text\"}", {"tag":[1,"private-tag"]}],
                    [1, 0, "{\"source\":\"private-image\"}"],
                    [0, "after"]
                ],
                "{\"summary\":\"private-copy\"}", true, "{\"trace\":\"private-result\"}"
            ]], {"kind":[1,"explicit"]}, [["snapshot","image/png"]]]
            """);

        var record = MessagePackSerializer.Deserialize<ToolResultRecord>(bytes);
        var rich = record.Result as ToolContentResult ?? throw new AssertionException("Missing legacy MCP result.");
        var rewritten = MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(record));

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(rich.IsError, Is.True);
        Assert.That(rich.Blocks, Is.EqualTo(new ToolContentBlock[]
        {
            new ToolContentBlock.Text("before"),
            new ToolContentBlock.File(0),
            new ToolContentBlock.Text("after")
        }));
        Assert.That(record.Files.Single().Sha256, Is.EqualTo("snapshot"));
        Assert.That(record.Metadata?["kind"], Is.EqualTo("explicit"));
        Assert.That(rewritten, Does.Not.Contain("private-"));
    }

    [Test]
    public void PromptDocumentResultRoundTripsWithoutBeingFlattened()
    {
        PromptDocument document =
        [
            new PromptTokenLimit(8,
                new PromptText("required "),
                new PromptText("optional content").WithPriority(0))
        ];
        var source = new ToolResultRecord("read_file", "file_system", "call-1", document)
        {
            Metadata = new Dictionary<string, object?> { ["kind"] = "file" },
        };

        var bytes = MessagePackSerializer.Serialize(source);
        var restored = MessagePackSerializer.Deserialize<ToolResultRecord>(bytes);

        var restoredDocument = restored.Result as PromptDocument;
        Assert.Multiple(() =>
        {
            Assert.That(restoredDocument, Is.Not.Null);
            Assert.That(restored.CallId, Is.EqualTo("call-1"));
            Assert.That(restoredDocument![0], Is.TypeOf<PromptTokenLimit>());
            Assert.That(((PromptTokenLimit)restoredDocument[0]).MaxTokens, Is.EqualTo(8));
            Assert.That(((PromptTokenLimit)restoredDocument[0])[1].Priority, Is.Zero);
            Assert.That(restored.Metadata?["kind"], Is.EqualTo("file"));
            Assert.That(restoredDocument.ToString(), Is.EqualTo(document.ToString()));
        });
    }

    [TestCase("null")]
    [TestCase("[1,true,{\"x\":0}]")]
    [TestCase("1.2300")]
    [TestCase("\"literal\"")]
    public void RoundTrip_WhenResultIsJson_PreservesJsonTypeAndSpelling(string json)
    {
        using var document = JsonDocument.Parse(json);
        var source = new ToolResultRecord("json", null, "call", document.RootElement);
        var restored = MessagePackSerializer.Deserialize<ToolResultRecord>(MessagePackSerializer.Serialize(source));
        Assert.That(restored.Result, Is.TypeOf<JsonElement>());
        Assert.That(((JsonElement)restored.Result!).GetRawText(), Is.EqualTo(json));
    }

    [Test]
    public async Task Capture_WhenStructuredObjectReturned_SerializesToDurableJsonElement()
    {
        var payload = new Dictionary<string, IReadOnlyList<string>>
        {
            ["answers"] = ["option A", "option B"]
        };
        var record = new ToolResultRecord("ask_user_question", "essential", "call-q", payload);
        var captured = await ToolResultCapture.CaptureAsync(record, Substitute.For<IBlobStorage>(), CancellationToken.None);
        var restored = MessagePackSerializer.Deserialize<ToolResultRecord>(MessagePackSerializer.Serialize(captured));

        Assert.That(restored.Result, Is.TypeOf<JsonElement>());
        var json = (JsonElement)restored.Result!;
        Assert.That(json.GetProperty("answers")[0].GetString(), Is.EqualTo("option A"));
    }

    [Test]
    public void StandalonePromptNodeResultRoundTripsWithoutDocumentWrapper()
    {
        PromptNode node = new PromptTokenLimit(8,
            new PromptText("required "),
            new PromptText("optional content").WithPriority(0));
        var source = new ToolResultRecord("read_file", "file_system", "call-1", node);

        var bytes = MessagePackSerializer.Serialize(source);
        var restored = MessagePackSerializer.Deserialize<ToolResultRecord>(bytes);

        Assert.Multiple(() =>
        {
            Assert.That(restored.Result, Is.TypeOf<PromptTokenLimit>());
            Assert.That(restored.Result, Is.Not.TypeOf<PromptDocument>());
            Assert.That(restored.Result!.ToString(), Is.EqualTo(node.ToString()));
        });
    }
}
