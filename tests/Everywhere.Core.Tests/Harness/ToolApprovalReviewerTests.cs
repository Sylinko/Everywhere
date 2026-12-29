using System.Runtime.CompilerServices;
using Avalonia.Headless.NUnit;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;
using Everywhere.Chat.Plugins.BuiltIn;
using Everywhere.Chat.Plugins.BuiltIn.FileSystem;
using Everywhere.Collections;
using Everywhere.Configuration;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.Prompting;
using Everywhere.Statistics;
using Tabler.Avalonia;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using AnthropicModelSession = Everywhere.Harness.AnthropicModelSession;
using MEAI = Microsoft.Extensions.AI;

namespace Everywhere.Core.Tests.Harness;

public sealed class ToolApprovalReviewerTests
{
    private readonly List<ReviewHarness> _harnesses = [];

    [TearDown]
    public void TearDown()
    {
        foreach (var harness in _harnesses) harness.Dispose();
        _harnesses.Clear();
    }

    [TestCase("allow", true)]
    [TestCase("deny", false)]
    public async Task ReviewAsync_ThroughChatClient_AdvertisesFlatNamesAndCompletesReadThenDecision(string decision, bool isAllowed)
    {
        var reviewer = CreateReviewer();
        var reasoning = new MEAI.TextReasoningContent("scope checked") { ProtectedData = "signature" };
        var result = await reviewer.ReviewAsync(new MEAI.ChatMessage(MEAI.ChatRole.Assistant, [reasoning, Read()]), Response(Decision(decision)));
        Assert.Multiple(() =>
        {
            Assert.That(result.Failure, Is.Null);
            Assert.That(result.IsAllowed, Is.EqualTo(isAllowed));
            Assert.That(result.Reason, Is.EqualTo("scope checked"));
            Assert.That(reviewer.Handler.ReadCount, Is.EqualTo(1));
            Assert.That(reviewer.Requests, Has.Count.EqualTo(2));
            foreach (var names in reviewer.AdvertisedNames) Assert.That(names, Is.EquivalentTo(new[] { "read_file", "submit_approval" }));
            var readCall = reviewer.Requests[1].SelectMany(message => message.Contents).OfType<MEAI.FunctionCallContent>().Single();
            var readResult = reviewer.Requests[1].SelectMany(message => message.Contents).OfType<MEAI.FunctionResultContent>().Single();
            Assert.That(readCall.Name, Is.EqualTo("read_file"));
            Assert.That(readResult.CallId, Is.EqualTo(readCall.CallId));
            Assert.That(readResult.Result?.ToString(), Does.Contain("print('hello')"));
            var historyReasoning = reviewer.Requests[1].SelectMany(message => message.Contents).OfType<MEAI.TextReasoningContent>().Single();
            Assert.That(historyReasoning.Text, Is.EqualTo("scope checked"));
            Assert.That(historyReasoning.ProtectedData, Is.EqualTo("signature"));
        });
    }

    [Test]
    public async Task ReviewAsync_WhenFileReadsAreDisabled_DoesNotAdvertiseOrExecuteReadFile()
    {
        var reviewer = CreateReviewer(canReadFiles: false);
        var result = await reviewer.ReviewAsync(Response(Read()));

        Assert.Multiple(() =>
        {
            Assert.That(reviewer.AdvertisedNames.Single(), Is.EqualTo(new[] { "submit_approval" }));
            Assert.That(reviewer.Handler.ReadCount, Is.Zero);
            Assert.That(result.IsAllowed, Is.False);
            Assert.That(result.Failure, Is.EqualTo(ToolApprovalFailure.InvalidResponse));
        });
    }

    [Test]
    public async Task ReviewAsync_WithReadsBetweenProse_RemindsTwiceThenFails()
    {
        var reviewer = CreateReviewer();
        var result = await reviewer.ReviewAsync(
            new MEAI.ChatMessage(MEAI.ChatRole.Assistant, "pending"), Response(Read()),
            new MEAI.ChatMessage(MEAI.ChatRole.Assistant, "pending"), Response(Read()), new MEAI.ChatMessage(MEAI.ChatRole.Assistant, "pending"));
        Assert.Multiple(() =>
        {
            Assert.That(reviewer.Handler.ReadCount, Is.EqualTo(2));
            Assert.That(reviewer.Requests, Has.Count.EqualTo(5));
            Assert.That(reviewer.Requests[^1].Count(message => message.Role == MEAI.ChatRole.User) - 1, Is.EqualTo(2));
            Assert.That(result.Failure, Is.EqualTo(ToolApprovalFailure.DecisionMissing));
            Assert.That(result.IsAllowed, Is.False);
        });
    }

    [TestCase(4, null)]
    [TestCase(5, ToolApprovalFailure.ReadLimitExceeded)]
    public async Task ReviewAsync_WithReadBudget_ReadsThreeThenNotifiesAndFailsOnFifth(int readBatches, ToolApprovalFailure? failure)
    {
        var reviewer = CreateReviewer();
        var responses = Enumerable.Range(0, readBatches)
            .Select(_ => Response(Read())).Append(Response(Decision())).ToArray();
        var result = await reviewer.ReviewAsync(responses);
        Assert.Multiple(() =>
        {
            Assert.That(reviewer.Handler.ReadCount, Is.EqualTo(3));
            Assert.That(result.Failure, Is.EqualTo(failure));
            Assert.That(result.IsAllowed, Is.EqualTo(failure is null));
            Assert.That(reviewer.Requests, Has.Count.EqualTo(5));
            Assert.That(reviewer.ToolResults.Any(content => content.Result?.ToString()?.Contains("No files were read") is true), Is.True);
        });
    }

    [Test]
    public async Task ReviewAsync_WhenTwoLongLogsShareOneBatch_FitsBothPagesInsideHalfTheContext()
    {
        var reviewer = CreateReviewer();
        reviewer.Configuration.ContextLimit = 8192;
        var firstPath = Path.GetTempFileName();
        var secondPath = Path.GetTempFileName();
        try
        {
            var first = string.Concat(Enumerable.Repeat("123456789🚀", 4000));
            var second = string.Concat(Enumerable.Repeat("987654321🚀", 4000));
            await File.WriteAllTextAsync(firstPath, first);
            await File.WriteAllTextAsync(secondPath, second);
            var result = await reviewer.ReviewAsync(Response(Read(firstPath), Read(secondPath)), Response(Decision("deny")));

            // Measure exactly what the reviewer sees, including the paths and both continuation cursors.
            var pages = reviewer.ToolResults.Select(content => content.Result?.ToString() ?? string.Empty).ToArray();
            Assert.That(pages, Has.Length.EqualTo(2));
            using var assertions = Assert.EnterMultipleScope();
            Assert.That(result.Failure, Is.Null);
            Assert.That(pages.Select(TokenHelper.EstimateTokenCount), Is.All.InRange(1900, 2048));
            AssertSplitLine(pages[0], first, 1);
            AssertSplitLine(pages[1], second, 1);
        }
        finally
        {
            File.Delete(firstPath);
            File.Delete(secondPath);
        }
    }

    [Test]
    public async Task ReviewAsync_WhenReadsSpanBatches_SharesRemainingBudgetThenStopsReading()
    {
        var reviewer = CreateReviewer();
        reviewer.Configuration.ContextLimit = 32768;
        var path = Path.GetTempFileName();
        try
        {
            var first = string.Concat(Enumerable.Repeat(" first", 750));
            var second = string.Concat(Enumerable.Repeat(" second", 1000));
            var log = string.Concat(Enumerable.Repeat("123456789🚀", 4000));
            await File.WriteAllLinesAsync(path, [first, second, log]);

            // The final read targets the counting handler, before the separate three-batch limit.
            var result = await reviewer.ReviewAsync(
                Response(Read(path, 1)),
                Response(Read(path, 2), Read(path, 3)),
                Response(Read()),
                Response(Decision("deny")));

            var pages = reviewer.ToolResults.Select(content => content.Result?.ToString() ?? string.Empty).ToArray();
            Assert.That(pages, Has.Length.EqualTo(4));
            using var assertions = Assert.EnterMultipleScope();
            Assert.That(result.Failure, Is.Null);
            Assert.That(result.IsAllowed, Is.False);
            Assert.That(pages[0], Does.Contain(first).And.Contain("offset=2."));
            Assert.That(pages[1], Does.Contain(second).And.Contain("offset=3."));
            AssertSplitLine(pages[2], log, 3);
            Assert.That(TokenHelper.EstimateTokenCount(pages[2]), Is.GreaterThan(4000));
            Assert.That(pages.Take(3).Sum(TokenHelper.EstimateTokenCount), Is.InRange(7800, 8000));
            Assert.That(reviewer.Handler.ReadCount, Is.Zero);
            Assert.That(pages[3], Does.Contain("submit_approval"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ReviewAsync_WithMixedReadsAndDecision_CompletesAtSubmission(bool isDecisionFirst)
    {
        var reviewer = CreateReviewer();
        var mixedResponse = isDecisionFirst ?
            Response(Decision("deny"), Read(), Read(), Read(), Read()) :
            Response(Read(), Read(), Read(), Read(), Decision("deny"));
        var result = await reviewer.ReviewAsync(
            mixedResponse, Response(Read()), Response(Read()), Response(Decision()));
        Assert.Multiple(() =>
        {
            Assert.That(reviewer.Handler.ReadCount, Is.EqualTo(isDecisionFirst ? 0 : 4));
            Assert.That(result.IsAllowed, Is.False);
            Assert.That(result.Failure, Is.Null);
            Assert.That(reviewer.Requests, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task ReviewAsync_WithReadFailure_ReturnsEvidenceAndStillRequiresDecision()
    {
        var reviewer = CreateReviewer();
        reviewer.Handler.ShouldFail = true;
        var result = await reviewer.ReviewAsync(Response(Read()), Response(Decision("deny")));
        Assert.Multiple(() =>
        {
            Assert.That(reviewer.Handler.ReadCount, Is.EqualTo(1));
            Assert.That(result.Failure, Is.Null);
            Assert.That(result.IsAllowed, Is.False);
            Assert.That(reviewer.ToolResults.Any(content => content.Result?.ToString()?.StartsWith("File read failed") is true), Is.True);
        });
    }

    [Test]
    public async Task ReviewAsync_WithConflictingDecisions_FirstSubmissionWins()
    {
        var reviewer = CreateReviewer();
        var result = await reviewer.ReviewAsync(Response(Read(), Decision(), Decision("deny")));
        Assert.Multiple(() =>
        {
            Assert.That(result.Failure, Is.Null);
            Assert.That(result.IsAllowed, Is.True);
            Assert.That(reviewer.Handler.ReadCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ReviewAsync_WithUnknownToolAfterDecision_IgnoresLaterCall()
    {
        var reviewer = CreateReviewer();
        var unknownCall = new MEAI.FunctionCallContent(Guid.NewGuid().ToString(), "unknown_tool", new Dictionary<string, object?>());
        var result = await reviewer.ReviewAsync(Response(Decision(), unknownCall));
        Assert.Multiple(() =>
        {
            Assert.That(result.Failure, Is.Null);
            Assert.That(result.IsAllowed, Is.True);
            Assert.That(reviewer.Requests, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task ReviewAsync_WithOutputLimitAfterSubmission_KeepsDecision()
    {
        var reviewer = CreateReviewer();
        var result = await reviewer.ReviewResponsesAsync(new MEAI.ChatResponse(Response(Decision())) { FinishReason = MEAI.ChatFinishReason.Length });
        Assert.Multiple(() =>
        {
            Assert.That(result.Failure, Is.Null);
            Assert.That(result.IsAllowed, Is.True);
        });
    }

    [Test]
    public async Task ReviewAsync_WithStreamFailureAfterDecision_KeepsDecision()
    {
        var reviewer = CreateReviewer();
        reviewer.StreamFailure = new IOException("Stream disconnected.");
        var result = await reviewer.ReviewAsync(Response(Decision()));
        Assert.Multiple(() =>
        {
            Assert.That(result.Failure, Is.Null);
            Assert.That(result.IsAllowed, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task ReviewAsync_WithSubmissionBeforeRetryableFailure_StopsWithoutReplay()
    {
        var reviewer = CreateReviewer(1);
        reviewer.StreamFailures.Enqueue(null);
        reviewer.StreamFailures.Enqueue(new IOException("Stream disconnected."));
        var discardedReasoning = new MEAI.TextReasoningContent("discarded") { ProtectedData = "discarded-signature" };
        var result = await reviewer.ReviewAsync(
            Response(Read()),
            new MEAI.ChatMessage(MEAI.ChatRole.Assistant, [discardedReasoning, Decision("deny")]),
            Response(Read()),
            Response(Decision()));
        Assert.Multiple(() =>
        {
            Assert.That(result.IsAllowed, Is.False);
            Assert.That(result.Failure, Is.Null);
            Assert.That(reviewer.Handler.ReadCount, Is.EqualTo(1));
            Assert.That(reviewer.Requests, Has.Count.EqualTo(2));
        });
        await reviewer.Recorder.Received(2).StartModelInvocationAsync(
            Arg.Is<StatisticsModelInvocationDraft>(draft => draft.Purpose == StatisticsModelInvocationPurpose.ToolApproval),
            Arg.Any<CancellationToken>());
        await reviewer.Recorder.Received(2).CompleteModelInvocationAsync(
            Arg.Any<Guid>(), Arg.Any<ChatUsageDetails>(), Arg.Any<DateTimeOffset>(), true, false, null, CancellationToken.None);
    }

    private static void AssertSplitLine(string page, string line, int offset)
    {
        var label = $"{offset}: ";
        var row = page.Split('\n').SingleOrDefault(value => value.StartsWith(label, StringComparison.Ordinal))
            ?? throw new AssertionException($"Missing line {offset} in read_file result.");
        var fragment = row[label.Length..].TrimEnd('\r');
        Assert.That(fragment, Is.Not.Empty);
        Assert.That(line, Does.StartWith(fragment));
        Assert.That(char.IsHighSurrogate(fragment.LastOrDefault()), Is.False);
        Assert.That(page, Does.Contain($"offset={offset}, column={fragment.Length + 1}."));
    }

    private static MEAI.ChatMessage Response(params MEAI.FunctionCallContent[] calls) => new(MEAI.ChatRole.Assistant, [.. calls]);

    private static MEAI.FunctionCallContent Read(string path = "task.py", int? line = null)
    {
        var arguments = new Dictionary<string, object?> { ["path"] = path };
        if (line is { } offset)
        {
            arguments["offset"] = offset;
            arguments["limit"] = 1;
        }

        return new MEAI.FunctionCallContent(Guid.NewGuid().ToString(), "read_file", arguments);
    }

    private static MEAI.FunctionCallContent Decision(string decision = "allow") => new(Guid.NewGuid().ToString(), "submit_approval",
        new Dictionary<string, object?> { ["decision"] = decision, ["reason"] = "scope checked" });

    private ReviewHarness CreateReviewer(int maxRetries = 0, bool canReadFiles = true)
    {
        var reviewer = new ReviewHarness(maxRetries, canReadFiles);
        _harnesses.Add(reviewer);
        return reviewer;
    }

    private sealed class ReviewHarness : IDisposable
    {
        public AssistantConfiguration Configuration => _generation.Session.Configuration;
        public CountingFileHandler Handler { get; } = new();
        public IStatisticsRecorder Recorder { get; } = Substitute.For<IStatisticsRecorder>();
        public List<MEAI.ChatMessage[]> Requests { get; } = [];
        public List<string[]> AdvertisedNames { get; } = [];
        public Exception? StreamFailure { get; set; }
        public Queue<Exception?> StreamFailures { get; } = new();
        public IEnumerable<MEAI.FunctionResultContent> ToolResults => Requests[^1].SelectMany(message => message.Contents).OfType<MEAI.FunctionResultContent>();

        private readonly MEAI.IChatClient _client = Substitute.For<MEAI.IChatClient>();
        private readonly GenerationContext _generation;
        private readonly ChatService _owner;
        private readonly FunctionCallContext _context;

        public ReviewHarness(int maxRetries, bool canReadFiles)
        {
            _client.GetService(Arg.Any<Type>(), Arg.Any<object?>()).Returns((object?)null);
            _client.GetResponseAsync(Arg.Any<IEnumerable<MEAI.ChatMessage>>(), Arg.Any<MEAI.ChatOptions>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromException<MEAI.ChatResponse>(new AssertionException("Approval must use the streaming API.")));

            var session = Substitute.For<ModelSession>(
                new AdvancedAssistantConfiguration { SupportsToolCall = true },
                new ModelConnection(ModelProviderSchema.Anthropic, "https://example.invalid", null, new HttpClient(), null, maxRetries));
            session.ChatClient.Returns(_client);
            session.Dialect.Returns(AnthropicModelSession.DialectName);
            session.CreateChatOptions(Arg.Any<IList<MEAI.AITool>?>(), Arg.Any<MEAI.ChatToolMode?>()).Returns(call =>
                new MEAI.ChatOptions
                {
                    Tools = call.ArgAt<IList<MEAI.AITool>?>(0),
                    ToolMode = call.ArgAt<MEAI.ChatToolMode?>(1)
                });

            var settings = new Settings(Substitute.For<IServiceProvider>());
            settings.SystemAssistant.AllowApprovalFileReads = canReadFiles;
            var factory = new FileHandlerContextFactory([Handler, new TextFileHandler()]);
            var plugin = new FileSystemPlugin(settings, factory, Substitute.For<ILogger<FileSystemPlugin>>());
            var manager = Substitute.For<IChatPluginManager>();
            manager.NativePlugins.Returns(new BindableList<NativeChatPlugin> { plugin });

            var constructor = typeof(ChatService).GetConstructors().Single();
            _owner = (ChatService)constructor.Invoke(constructor.GetParameters().Select(parameter => parameter.ParameterType switch
            {
                var type when type == typeof(Settings) => (object)settings,
                var type when type == typeof(IChatPluginManager) => manager,
                var type when type == typeof(IStatisticsRecorder) => Recorder,
                var type when type == typeof(ILogger<ChatService>) => Substitute.For<ILogger<ChatService>>(),
                _ => null
            }).ToArray());

            var chatContext = new RootChatContext(new ChatData(), null);
            _generation = new GenerationContext(
                new ServiceCollection().BuildServiceProvider(),
                session,
                null,
                Substitute.For<IPromptRenderer>(),
                "constraints",
                Modalities.Text,
                80,
                -1,
                new GenerationApprovalState(ToolApprovalMode.Auto),
                true,
                chatContext.Data.RootNode);
            var function = plugin.GetChatFunctions().First();
            _context = new FunctionCallContext(
                _generation.Services,
                chatContext,
                plugin.CreateSnapshot(new(), new(), [function]).Bindings[0],
                new FunctionCallChatMessage(TablerIconKind.File, new DirectLocaleKey("test")),
                new MEAI.FunctionCallContent(Guid.NewGuid().ToString(), function.Function.Name, new Dictionary<string, object?>()),
                new ObservableToolRulesets(),
                _generation,
                _owner);
        }

        public Task<ToolApprovalResult> ReviewAsync(params MEAI.ChatMessage[] responses) =>
            ReviewResponsesAsync(responses.Select(response => new MEAI.ChatResponse(response)).ToArray());

        public Task<ToolApprovalResult> ReviewResponsesAsync(params MEAI.ChatResponse[] responses)
        {
            var pending = new Queue<MEAI.ChatResponse>(responses);
            _client.GetStreamingResponseAsync(Arg.Any<IEnumerable<MEAI.ChatMessage>>(), Arg.Any<MEAI.ChatOptions>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    Requests.Add(call.ArgAt<IEnumerable<MEAI.ChatMessage>>(0).ToArray());
                    var options = call.ArgAt<MEAI.ChatOptions>(1);
                    AdvertisedNames.Add(options.Tools?.OfType<MEAI.AIFunctionDeclaration>().Select(function => function.Name).ToArray() ?? []);
                    return StreamAsync(pending.Dequeue());
                });
            return ((IToolApprovalReviewer)_owner).ReviewApprovalAsync(_context, null, CancellationToken.None);
        }

        private async IAsyncEnumerable<MEAI.ChatResponseUpdate> StreamAsync(MEAI.ChatResponse response, [EnumeratorCancellation] CancellationToken token = default)
        {
            foreach (var message in response.Messages)
            {
                foreach (var content in message.Contents)
                {
                    token.ThrowIfCancellationRequested();
                    await Task.Yield();
                    yield return new MEAI.ChatResponseUpdate { Role = message.Role, Contents = [content] };
                }
            }

            var failure = StreamFailures.Count > 0 ? StreamFailures.Dequeue() : StreamFailure;
            if (failure is not null) throw failure;
            yield return new MEAI.ChatResponseUpdate
            {
                Role = MEAI.ChatRole.Assistant,
                FinishReason = response.FinishReason ?? MEAI.ChatFinishReason.ToolCalls,
                Contents = [new MEAI.UsageContent(new MEAI.UsageDetails { InputTokenCount = 12 })]
            };
        }

        public void Dispose()
        {
            _context.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _context.ChatContext.Root.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _context.ChatContext.Data.Dispose();
            _generation.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _client.Dispose();
        }
    }

    private sealed class CountingFileHandler : FileHandler
    {
        public int ReadCount { get; private set; }
        public bool ShouldFail { get; set; }

        public override ValueTask<FileHandlerContext?> TryCreateContextAsync(string path, string workingDirectory, CancellationToken cancellationToken)
        {
            var context = path == "task.py" ? new FileHandlerContext(this, path, workingDirectory) : null;
            return ValueTask.FromResult(context);
        }

        public override ValueTask<FileReadResult> ReadAsync(FileHandlerContext context, int offset, int limit, CancellationToken cancellationToken)
        {
            ReadCount++;
            if (ShouldFail) throw new IOException("missing file");
            return ValueTask.FromResult(new FileReadResult { Items = [new("print('hello')")], Offset = offset, Unit = "line", HasMore = false });
        }
    }
}
