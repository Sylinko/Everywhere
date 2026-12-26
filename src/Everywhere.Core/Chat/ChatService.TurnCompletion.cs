using Everywhere.Harness;
using Everywhere.Statistics;
using Microsoft.Extensions.Logging;
using MEAI = Microsoft.Extensions.AI;

namespace Everywhere.Chat;

partial class ChatService
{
    /// <inheritdoc />
    public event Func<ChatTurnCompletion, CancellationToken, Task>? TurnCompleted;

    // A tool cycle may already have written text to this same node. Only output from the
    // final attempt counts; reasoning and provider signatures alone are not a reply.
    private static bool HasVisibleReply(AssistantChatMessage message, int firstSpanIndex)
    {
        return message.Spans.AsValueEnumerable()
            .Skip(firstSpanIndex)
            .Any(static span =>
                span is AssistantChatMessageImageSpan { ImageOutput: not null } ||
                span is AssistantChatMessageTextSpan text && !string.IsNullOrWhiteSpace(text.Content));
    }

    private static bool CanCompleteTurn(RootChatContext root, GenerationContext generation)
    {
        return root.Data.SelectedNodes[^1] == generation.AppendTailNode &&
            root is
            {
                HasActiveBackgroundJobsForCurrentTurn: false,
                PendingInputs: { WaitingCount: 0, HasPendingWakes: false }
            };
    }

    private void QueueTurnCompletion(
        RootChatContext root,
        GenerationContext generation,
        ChatMessageNode assistantNode,
        TurnCompletionInput input)
    {
        var assistant = (AssistantChatMessage)assistantNode.Message;
        root.RunTurnCompletionAsync(generation, NotifyAsync).Detach(_logger.ToExceptionHandler());

        async Task NotifyAsync(CancellationToken token)
        {
            if (TurnCompleted is not { } handlers ||
                !CanCompleteTurn(root, generation) ||
                root.IsBusy ||
                assistant.IsCanceled ||
                assistant.Error is not null ||
                !ReferenceEquals(assistantNode.Message, assistant))
            {
                return;
            }

            foreach (var handler in Delegate.EnumerateInvocationList(handlers))
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                var completion = new ChatTurnCompletion(root, assistantNode, CompleteAsync);
                try
                {
                    await handler(completion, token);
                }
                catch (OperationCanceledException) { }
                catch (Exception error)
                {
                    _logger.LogWarning(error, "A turn completion handler failed");
                }
                finally
                {
                    completion.Expire();
                }
            }

            async Task<string?> CompleteAsync(string prompt, CancellationToken cancellationToken)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellationToken);
                linked.Token.ThrowIfCancellationRequested();
                try
                {
                    // Re-selecting the branch here could pick up a newly compressed history or
                    // re-render attachments, strategies, tools and reminders differently.
                    var reply = await ChatHistoryBuilder.CaptureAssistantReplyAsync(
                        root,
                        generation,
                        assistant,
                        input.FirstSpanIndex,
                        linked.Token);
                    // A sync commit can replace a message body while retaining its node.
                    if (reply.Count == 0 || !ReferenceEquals(assistantNode.Message, assistant))
                    {
                        return null;
                    }

                    var session = generation.Session;
                    var response = await ReadResponseAsync(
                        session,
                        [.. input.History, .. reply, new MEAI.ChatMessage(MEAI.ChatRole.User, prompt)],
                        session.CreateChatOptions(input.Tools, MEAI.ChatToolMode.None),
                        root.Data.Metadata.Id,
                        assistantNode.Id,
                        StatisticsModelInvocationPurpose.TurnCompletion,
                        null,
                        null,
                        linked.Token,
                        requestOptions: new ChatRequestOptions(0));
                    linked.Token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(assistantNode.Message, assistant) ||
                        response.FunctionCalls.Count > 0 ||
                        string.IsNullOrWhiteSpace(response.Text))
                    {
                        return null;
                    }

                    return response.Text.Trim();
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception error)
                {
                    _logger.LogDebug(error, "Turn completion request failed");
                    return null;
                }
            }
        }
    }

    private sealed record TurnCompletionInput(
        IList<MEAI.ChatMessage> History,
        IList<MEAI.AITool>? Tools,
        int FirstSpanIndex
    );
}
