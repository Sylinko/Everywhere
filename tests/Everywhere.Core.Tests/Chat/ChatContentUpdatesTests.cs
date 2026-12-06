using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Views;
using Everywhere.I18N;
using Tabler.Avalonia;

namespace Everywhere.Core.Tests.Chat;

[TestFixture]
public class ChatContentUpdatesTests
{
    [AvaloniaTest]
    public async Task TextAppend_ToEarlierAndLatestSources_UpdatesBothWithoutTurnInvalidation()
    {
        await using var context = new RootChatContext(new ChatData(), null);
        context.Data.StartTurn(new UserChatMessage("Parallel retained output", []));
        var first = new AssistantChatMessage();
        var earlier = new AssistantChatMessageTextSpan("earlier");
        first.AddSpan(earlier);
        context.Data.Append(first);
        var latest = new AssistantChatMessage { IsBusy = true };
        var tail = new AssistantChatMessageTextSpan("tail");
        latest.AddSpan(tail);
        context.Data.Append(latest);
        await context.Presentation.PrepareInitialWindowAsync();
        var rows = context.Presentation.Rows.OfType<AssistantTextOutputPresentationRow>().ToArray();
        var turnInvalidations = 0;
        context.Data.SelectedTurns.Single().Invalidated += (_, _) => turnInvalidations++;
        await context.DispatchAsync(() =>
        {
            earlier.ContentMarkdownBuilder.Append(" changed");
            tail.ContentMarkdownBuilder.Append(" changed");
        });

        // Observe the normal subscriptions, not Prepare/Refresh, which could conceal a lost event.
        for (var attempt = 0; attempt < 500 && rows.Any(row => row.Markdown.DocumentUpdate?.Version != row.TextSpan.ContentMarkdownBuilder.Version); attempt++)
        {
            await Task.Delay(10);
        }
        Assert.That(rows.All(row => row.Markdown.DocumentUpdate?.Version == row.TextSpan.ContentMarkdownBuilder.Version), Is.True);
        Assert.That(turnInvalidations, Is.Zero);
    }

    [AvaloniaTest]
    public async Task ReasoningVisibility_WhenClearedAndRepopulated_ReconcilesOnlyItsMembership()
    {
        await using var context = new RootChatContext(new ChatData(), null);
        context.Data.StartTurn(new UserChatMessage("Question", []));
        var assistant = new AssistantChatMessage { IsBusy = true };
        var reasoning = new AssistantChatMessageReasoningSpan();
        var text = new AssistantChatMessageTextSpan("Answer");
        assistant.AddSpan(reasoning);
        assistant.AddSpan(text);
        context.Data.Append(assistant);
        await context.Presentation.PrepareInitialWindowAsync();
        var output = context.Presentation.Rows.OfType<AssistantTextOutputPresentationRow>().Single();

        reasoning.ReasoningMarkdownBuilder.Append("visible");
        Dispatcher.UIThread.RunJobs();
        Assert.That(context.Presentation.Rows.OfType<ActivityGroupPresentationRow>().Single().Items.Single().Source, Is.SameAs(reasoning));
        reasoning.ReasoningMarkdownBuilder.Clear();
        Dispatcher.UIThread.RunJobs();
        Assert.That(context.Presentation.Rows.OfType<ActivityGroupPresentationRow>(), Is.Empty);
        reasoning.ReasoningMarkdownBuilder.Append("visible again");
        Dispatcher.UIThread.RunJobs();
        Assert.That(context.Presentation.Rows.OfType<ActivityGroupPresentationRow>().Single().Items.Single().Source, Is.SameAs(reasoning));
        Assert.That(context.Presentation.Rows.OfType<AssistantTextOutputPresentationRow>().Single(), Is.SameAs(output));
    }

    [AvaloniaTest]
    public void TextSubscription_ArrivalDuringCallbackAndDisposal_PreservesFinalValueAndDropsStaleWork()
    {
        var source = new ChatTextBuffer();
        var observed = new List<string>();
        using var subscription = new ChatTextSubscription(source, () =>
        {
            observed.Add(source.ToString());
            if (observed.Count == 1)
            {
                source.Append(" second");
            }
        });
        source.Append("first");
        Dispatcher.UIThread.RunJobs();
        Assert.That(observed, Is.EqualTo(new[] { "first", "first second" }));
        source.Append(" stale");
        subscription.Dispose();
        Dispatcher.UIThread.RunJobs();
        Assert.That(observed, Has.Count.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task TextAndNestedDetailChanges_PreserveDurabilityWithoutInvalidatingAncestorTurn()
    {
        await using var context = new RootChatContext(new ChatData(), null);
        context.Data.StartTurn(new UserChatMessage("Parent", []));
        var assistant = new AssistantChatMessage { IsBusy = true };
        var text = new AssistantChatMessageTextSpan("answer");
        var function = new FunctionCallChatMessage(TablerIconKind.Tool, new DirectLocaleKey("Child task"));
        var child = new ChatData();
        var subagent = new ChatPluginSubagentDisplayBlock(child);
        function.DisplaySink.Add(subagent);
        assistant.AddSpan(text);
        assistant.AddSpan(new AssistantChatMessageFunctionCallSpan(function));
        context.Data.Append(assistant);
        child.StartTurn(new UserChatMessage("Child", []));
        var childAssistant = new AssistantChatMessage();
        var childText = new AssistantChatMessageTextSpan("child answer");
        childAssistant.AddSpan(childText);
        child.Append(childAssistant);
        await context.Presentation.PrepareInitialWindowAsync();
        Dispatcher.UIThread.RunJobs();
        context.Data.PersistenceDirtyState.Acknowledge(context.Data.PersistenceDirtyState.Capture());
        child.PersistenceDirtyState.Acknowledge(child.PersistenceDirtyState.Capture());
        var durability = 0;
        var invalidations = 0;
        var detailChanges = 0;
        context.Data.DurableChanged += (_, _) => durability++;
        context.Data.SelectedTurns.Single().Invalidated += (_, _) => invalidations++;
        subagent.Invalidated += (_, _) => detailChanges++;
        await context.DispatchAsync(() =>
        {
            text.ContentMarkdownBuilder.Append(" more");
            childText.ContentMarkdownBuilder.Append(" child more");
        });
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(durability, Is.EqualTo(2));
            Assert.That(invalidations, Is.Zero);
            Assert.That(detailChanges, Is.Zero);
        });
        Assert.That(context.Data.PersistenceDirtyState.Capture().Single().Kind, Is.EqualTo(ChatNodeChangeKind.Payload));
        Assert.That(child.PersistenceDirtyState.Capture().Single().Kind, Is.EqualTo(ChatNodeChangeKind.Payload));
        child.Metadata.Rename("Renamed child");
        Assert.That(detailChanges, Is.EqualTo(1));
        Assert.That(invalidations, Is.Zero);
    }

    [Test]
    public void NormalizedReasoningPrefix_WhenWhitespaceStreamsAndBufferClears_PreservesPreviewSemantics()
    {
        var buffer = new ChatTextBuffer();
        buffer.Append(new string(' ', 10000));
        Assert.That(buffer.GetNormalizedPrefix(200), Is.Empty);
        buffer.Append("first\n  second");
        Assert.That(buffer.GetNormalizedPrefix(200), Is.EqualTo("first second"));
        buffer.Append(new string('x', 300));
        Assert.That(buffer.GetNormalizedPrefix(200), Has.Length.EqualTo(200));
        buffer.Clear().Append("new\tpreview");
        Assert.That(buffer.GetNormalizedPrefix(200), Is.EqualTo("new preview"));
    }
}
