namespace Everywhere.Chat;

/// <summary>
/// A single subscriber's opportunity to ask the just-finished turn's model a private follow-up.
/// The request and its response never enter the conversation.
/// </summary>
public sealed class ChatTurnCompletion
{
    /// <summary>
    /// Gets the conversation that completed the turn.
    /// </summary>
    public RootChatContext Context { get; }

    /// <summary>
    /// Gets the final assistant response, which may be followed by a compression checkpoint.
    /// </summary>
    public ChatMessageNode AssistantNode { get; }

    private Func<string, CancellationToken, Task<string?>>? _complete;

    internal ChatTurnCompletion(
        RootChatContext context,
        ChatMessageNode assistantNode,
        Func<string, CancellationToken, Task<string?>> complete)
    {
        Context = context;
        AssistantNode = assistantNode;
        _complete = complete;
    }

    /// <summary>
    /// Appends one hidden user prompt after the final assistant reply, disabling tool calls and retries.
    /// Await this once during the callback. Returns null for an expired request, a failed request,
    /// an empty answer or an attempted tool call. Cancellation propagates to the caller.
    /// </summary>
    public Task<string?> CompleteAsync(string prompt, CancellationToken cancellationToken)
    {
        var complete = Interlocked.Exchange(ref _complete, null);
        if (complete is null || string.IsNullOrWhiteSpace(prompt))
        {
            return Task.FromResult<string?>(null);
        }

        return complete(prompt, cancellationToken);
    }

    internal void Expire() => Interlocked.Exchange(ref _complete, null);
}
