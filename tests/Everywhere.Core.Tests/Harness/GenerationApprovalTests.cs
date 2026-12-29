using System.Reflection;
using System.Text.Json;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;
using Everywhere.Chat.Plugins.BuiltIn;
using Everywhere.Chat.Plugins.BuiltIn.FileSystem;
using Everywhere.Configuration;
using Everywhere.Harness;
using Everywhere.I18N;
using Tabler.Avalonia;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Everywhere.Core.Tests.Harness;

public sealed class GenerationApprovalTests
{
    [Test]
    public async Task GenerationContext_WhenCompressionAdvancesTail_KeepsWritableAssistantAndExecutionBranch()
    {
        using var session = CreateSession();
        using var data = new ChatData();
        data.StartTurn(new UserChatMessage("request", []));
        var assistant = data.Append(new AssistantChatMessage());
        await using var generation = CreateGeneration(session, data);
        var compression = generation.Append(new ContextCompressionChatMessage(data.RootNode.Id, "model", ContextCompressionTrigger.Automatic, null, null));
        Assert.That(generation.CurrentAssistantNode, Is.SameAs(assistant));
        Assert.That(generation.AppendTailNode, Is.SameAs(compression));

        var alternative = data.CreateBranchOn(assistant, new AssistantChatMessage());
        var nextAssistant = generation.Append(new AssistantChatMessage());
        Assert.Multiple(() =>
        {
            Assert.That(nextAssistant.Parent, Is.SameAs(compression));
            Assert.That(generation.CurrentAssistantNode, Is.SameAs(nextAssistant));
            Assert.That(generation.GetPath(), Does.Not.Contain(alternative));
            Assert.That(data.SelectedNodes[^1], Is.SameAs(alternative));
        });
    }

    [Test]
    public async Task BuildApprovalInput_AfterPreOutputCompression_UsesCheckpointAndOnlyEarlierCalls()
    {
        using var session = CreateSession();
        using var data = new ChatData();
        await using var runtime = new RootChatContext(data, null);
        data.StartTurn(new UserChatMessage("Earlier request", []));
        var previous = new AssistantChatMessage();
        var covered = data.Append(previous);
        previous.AddSpan(new AssistantChatMessageFunctionCallSpan(Completed("compressed_call")));

        data.StartTurn(new UserChatMessage("Current request", []));
        var assistant = new AssistantChatMessage();
        data.Append(assistant);
        await using var generation = CreateGeneration(session, data);
        var checkpoint = new ContextCompressionChatMessage(covered.Id, "model", ContextCompressionTrigger.Automatic, null, null);
        generation.Append(checkpoint);
        checkpoint.Complete("Compressed instructions", false, DateTimeOffset.UtcNow);

        // The assistant is still writable before the checkpoint. Later batches and
        // steers can already exist when this invocation reaches its approval gate.
        await using var invocation = CreateInvocation(runtime, generation, CreateReviewer(_ => ToolApprovalResult.Allow("ok")));
        var span = new AssistantChatMessageFunctionCallSpan(Completed("prior_call"));
        assistant.AddSpan(span);
        span.Add(invocation.FunctionCallChatMessage);
        assistant.AddSpan(new AssistantChatMessageFunctionCallSpan(Completed("later_call")));
        generation.Append(new UserChatMessage("Later steer", []) { DeliveryMode = ChatInputDeliveryMode.Steer });

        using var json = JsonDocument.Parse(await BuildApprovalInputAsync(invocation, null));
        var history = json.RootElement.GetProperty("EFFECTIVE_HISTORY").EnumerateArray().ToArray();
        var facts = history.Where(entry => entry.GetProperty("Role").GetString() == "fact");
        var summary = history.Single(entry => entry.GetProperty("Role").GetString() == "checkpoint");
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(summary.GetProperty("Content").GetString(), Does.Contain("Compressed instructions"));
        Assert.That(facts.Select(entry => entry.GetProperty("Tool").GetString()), Is.EqualTo(new[] { "prior_call" }));
        Assert.That(history.Any(entry => entry.TryGetProperty("Content", out var content) && content.GetString() == "Later steer"), Is.False);

        static FunctionCallChatMessage Completed(string name)
        {
            var message = new FunctionCallChatMessage(TablerIconKind.File, null);
            message.AddCall(new ToolCallRecord(name, "test", name, null));
            message.AddResult(new ToolResultRecord(name, "test", name, "done"));
            return message;
        }
    }

    [Test]
    public async Task BuildApprovalInput_WithAttachmentsAndStructuredArguments_PreservesExplicitContract()
    {
        using var session = CreateSession();
        using var data = new ChatData();
        await using var runtime = new RootChatContext(data, null);
        data.StartTurn(new UserChatMessage("Run the task", [new TextAttachment(new DirectLocaleKey("source"), "task content 中文")]));
        await using var generation = CreateGeneration(session, data);
        await using var invocation = CreateInvocation(runtime, generation, CreateReviewer(_ => ToolApprovalResult.Allow("ok")));
        var arguments = invocation.FunctionCallContent.Arguments ?? throw new AssertionException("Missing arguments.");
        arguments["enabled"] = true;
        arguments["limit"] = 12;
        arguments["optional"] = null;
        using var structure = JsonDocument.Parse("""{ "paths": ["task.py"], "nested": { "safe": false } }""");
        arguments["data"] = structure.RootElement.Clone();
        var paths = new[] { "task.py" };
        var scope = ToolApprovalScope.Create("File operation", new ToolApprovalFileScope(paths, true),
            ToolApprovalInputJsonSerializerContext.ForPrompt.ToolApprovalFileScope);
        paths[0] = "changed.py";
        var input = await BuildApprovalInputAsync(invocation, scope);
        using var json = JsonDocument.Parse(input);
        var root = json.RootElement;
        var pending = root.GetProperty("PENDING_ACTION").GetProperty("Arguments");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.GetProperty("EXECUTION_CONSTRAINTS").GetString(), Is.EqualTo("constraints"));
            Assert.That(root.GetProperty("EFFECTIVE_HISTORY")[0].GetProperty("Content").GetString(), Is.EqualTo("Run the task"));
            Assert.That(root.GetProperty("EFFECTIVE_HISTORY")[1].GetProperty("Attachment").GetProperty("Text").GetString(), Is.EqualTo("task content 中文"));
            Assert.That(input, Does.Contain("中文"));
            Assert.That(pending.GetProperty("enabled").GetBoolean(), Is.True);
            Assert.That(pending.GetProperty("limit").GetInt32(), Is.EqualTo(12));
            Assert.That(pending.GetProperty("optional").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(pending.GetProperty("data").GetProperty("nested").GetProperty("safe").GetBoolean(), Is.False);
            var consent = root.GetProperty("CONSENT_SCOPE");
            Assert.That(consent.GetProperty("Operation").GetString(), Is.EqualTo("File operation"));
            Assert.That(consent.GetProperty("Details").GetProperty("Paths")[0].GetString(), Is.EqualTo("task.py"));
            Assert.That(consent.GetProperty("Details").GetProperty("RequiresExplicitApproval").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task RequestConsentAsync_AfterImmediateChange_PreservesEnteredModeAndChangesNextInvocation()
    {
        using var session = CreateSession();
        using var data = new ChatData();
        await using var runtime = new RootChatContext(data, null);
        await using var generation = CreateGeneration(session, data);
        var reviews = 0;
        var reviewer = CreateReviewer(_ =>
        {
            reviews++;
            return ToolApprovalResult.Deny("not authorized");
        });

        await using var first = CreateInvocation(runtime, generation, reviewer);
        generation.ApprovalState.Mode = ToolApprovalMode.FullAccess;
        await using var next = CreateInvocation(runtime, generation, reviewer);
        var firstDecision = await first.RequestConsentAsync("forced", new DirectLocaleKey("test"));
        var nextDecision = await next.RequestConsentAsync("forced", new DirectLocaleKey("test"));
        Assert.Multiple(() =>
        {
            Assert.That(first.ApprovalMode, Is.EqualTo(ToolApprovalMode.Auto));
            Assert.That(firstDecision.IsAccepted, Is.False);
            Assert.That(nextDecision.IsAccepted, Is.True);
            Assert.That(reviews, Is.EqualTo(1));
            Assert.That(first.FunctionCallChatMessage.IsWaitingForUserInput, Is.False);
        });
    }

    [Test]
    public async Task RequestConsentAsync_WithRememberedScope_DoesNotInvokeReviewer()
    {
        using var session = CreateSession();
        using var data = new ChatData();
        await using var runtime = new RootChatContext(data, null);
        await using var generation = CreateGeneration(session, data);
        await using var invocation = CreateInvocation(
            runtime,
            generation,
            CreateReviewer(_ => throw new AssertionException("Remembered consent must bypass review.")));
        runtime.ToolBypassApprovalRulesets[ToolSettingsKey.ForPermission(invocation.ChatPlugin, invocation.ChatFunction, "path")] = true;
        var decision = await invocation.RequestConsentAsync("path", new DirectLocaleKey("test"));
        Assert.That(decision.IsAccepted, Is.True);
    }

    [Test]
    public async Task GenerationContext_WithChild_SharesEnvironmentButNotGeneration()
    {
        using var session = CreateSession();
        using var data = new ChatData();
        await using var runtime = new RootChatContext(data, null);
        await using var generation = CreateGeneration(session, data);
        typeof(ChatContext).GetProperty(nameof(ChatContext.GenerationContext))?.SetValue(runtime, generation);
        var child = runtime.CreateNested("test child");
        generation.ApprovalState.Mode = ToolApprovalMode.FullAccess;
        Assert.Multiple(() =>
        {
            Assert.That(child.InheritedApprovalState, Is.SameAs(generation.ApprovalState));
            Assert.That(child.InheritedApprovalState?.Mode, Is.EqualTo(ToolApprovalMode.FullAccess));
            Assert.That(child.GenerationContext, Is.Null);
            Assert.That(child.WorkingDirectory, Is.EqualTo(((ChatContext)runtime).WorkingDirectory));
            Assert.That(child.UserInterfaceBroker, Is.SameAs(runtime.UserInterfaceBroker));
            Assert.That(child.VisualState, Is.Not.SameAs(runtime.VisualState));
        });
    }

    [Test]
    public async Task EnterFunctionCallContext_WhenSuppressed_RestoresAmbientValue()
    {
        using var session = CreateSession();
        using var data = new ChatData();
        await using var runtime = new RootChatContext(data, null);
        await using var generation = CreateGeneration(session, data);
        await using var first = CreateInvocation(runtime, generation, CreateReviewer(_ => ToolApprovalResult.Allow("ok")));
        using (generation.EnterFunctionCallContext(first))
        {
            using (generation.SuppressFunctionCallContext()) Assert.That(generation.FunctionCallContext.Value, Is.Null);
            Assert.That(generation.FunctionCallContext.Value, Is.SameAs(first));
        }

        Assert.That(generation.FunctionCallContext.Value, Is.Null);
    }

    private static Task<string> BuildApprovalInputAsync(FunctionCallContext invocation, ToolApprovalScope? scope)
    {
        var constructor = typeof(ChatService).GetConstructors().Single();
        var service = (ChatService)constructor.Invoke(new object?[constructor.GetParameters().Length]);
        var method = typeof(ChatService).GetMethod("BuildApprovalInputWithLimitAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new AssertionException("Missing approval input builder.");
        var limit = invocation.GenerationContext.Session.Configuration.ContextLimit;
        return method.Invoke(service, [invocation, scope, limit, CancellationToken.None]) as Task<string>
            ?? throw new AssertionException("Missing approval input task.");
    }

    private static ModelSession CreateSession()
    {
        var session = Substitute.For<ModelSession>(
            new AdvancedAssistantConfiguration(),
            new ModelConnection(ModelProviderSchema.OpenAI, "https://example.invalid", null, new HttpClient(), null));
        session.Dialect.Returns("openai");
        session.ChatClient.Returns(Substitute.For<IChatClient>());
        return session;
    }

    private static GenerationContext CreateGeneration(ModelSession session, ChatData data) =>
        new(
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
            data.SelectedNodes[^1]);

    private static IToolApprovalReviewer CreateReviewer(Func<FunctionCallContext, ToolApprovalResult> review)
    {
        var reviewer = Substitute.For<IToolApprovalReviewer>();
        reviewer.ReviewApprovalAsync(
                Arg.Any<FunctionCallContext>(),
                Arg.Any<ToolApprovalScope?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo => Task.FromResult(review(callInfo.ArgAt<FunctionCallContext>(0))));
        return reviewer;
    }

    private static FunctionCallContext CreateInvocation(
        ChatContext context,
        GenerationContext generation,
        IToolApprovalReviewer approvalReviewer)
    {
        var plugin = new FileSystemPlugin(
            new Settings(Substitute.For<IServiceProvider>()),
            new FileHandlerContextFactory([]),
            Substitute.For<ILogger<FileSystemPlugin>>());
        var function = plugin.GetChatFunctions().First();
        var call = new FunctionCallContent(Guid.NewGuid().ToString(), function.Function.Name, new Dictionary<string, object?>());
        return new FunctionCallContext(
            generation.Services,
            context,
            plugin.CreateSnapshot(new(), new(), [function]).Bindings[0],
            new FunctionCallChatMessage(TablerIconKind.File, new DirectLocaleKey("test")),
            call,
            new ObservableToolRulesets(),
            generation,
            approvalReviewer);
    }
}
