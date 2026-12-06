using Everywhere.Chat;

namespace Everywhere.Views;

/// <summary>
/// Lightweight reasoning header values. The full text is read only by a realized detail view.
/// </summary>
public sealed record ChatReasoningState(
    string PreviewText,
    DateTimeOffset CreatedAt,
    DateTimeOffset? FinishedAt,
    bool IsRunning)
{
    /// <summary>
    /// Captures the normalized preview without cloning the complete reasoning stream.
    /// </summary>
    public static ChatReasoningState Capture(AssistantChatMessage assistant, AssistantChatMessageReasoningSpan span)
    {
        return new ChatReasoningState(
            span.ReasoningMarkdownBuilder.GetNormalizedPrefix(200),
            span.CreatedAt,
            span.FinishedAt,
            assistant.IsBusy && span.FinishedAt is null);
    }
}
