using System.Text;
using Markdig;

namespace Everywhere.Chat;

/// <summary>
/// Immutable plain-text preview snapshot projected from a single conversation turn.
/// </summary>
public sealed record ChatTurnPreviewSnapshot(
    string Question,
    string Answer,
    string? Status,
    bool IsError
)
{
    /// <summary>
    /// Gets a value indicating whether this snapshot contains assistant answer text.
    /// </summary>
    public bool HasAnswer => !string.IsNullOrWhiteSpace(Answer);

    /// <summary>
    /// Gets a value indicating whether this snapshot contains a status or error line.
    /// </summary>
    public bool HasStatus => !string.IsNullOrWhiteSpace(Status);

    /// <summary>
    /// Gets a value indicating whether any preview section has displayable content.
    /// </summary>
    public bool HasContent => !string.IsNullOrWhiteSpace(Question) || HasAnswer || HasStatus;
}

/// <summary>
/// Projects conversation turns and loaded messages into bounded plain-text preview snapshots.
/// </summary>
public static class ChatTurnPreviewExtractor
{
    private const int MaximumQuestionLength = 512;
    private const int MaximumAnswerLength = 768;
    private const int MaximumStatusLength = 512;

    /// <summary>
    /// Extracts the raw markdown or label text representing a turn's starting user message.
    /// </summary>
    public static string ExtractQuestionSource(ChatMessage? message)
    {
        var question = message switch
        {
            UserChatMessage user when !string.IsNullOrWhiteSpace(user.Content) => user.Content,
            UserChatMessage user => string.Join(" · ", user.Attachments.Select(attachment => attachment.HeaderKey.ToString())),
            UserActionChatMessage action => action.HeaderKey?.ToString() ?? action.Content ?? string.Empty,
            _ => string.Empty
        };

        return question.TruncateUtf16(MaximumQuestionLength);
    }

    /// <summary>
    /// Converts markdown text to trimmed plain text for compact preview rendering.
    /// </summary>
    public static string FormatPlainText(string markdown) => Markdown.ToPlainText(markdown).Trim();

    /// <summary>
    /// Extracts a preview snapshot from loaded nodes belonging to a single turn path.
    /// </summary>
    public static ChatTurnPreviewSnapshot Extract(IReadOnlyList<ChatMessageNode> nodes)
    {
        var messages = new List<ChatMessage>(nodes.Count);
        foreach (var node in nodes)
        {
            if (node.IsMessageLoaded)
            {
                messages.Add(node.Message);
            }
        }

        return Extract(messages);
    }

    /// <summary>
    /// Extracts a preview snapshot from ordered messages belonging to a single turn path.
    /// </summary>
    public static ChatTurnPreviewSnapshot Extract(IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Count == 0)
        {
            return new ChatTurnPreviewSnapshot(string.Empty, string.Empty, null, false);
        }

        var question = FormatPlainText(ExtractQuestionSource(messages[0]));
        var answerBuilder = new StringBuilder();
        AssistantChatMessage? lastAssistant = null;
        ActionChatMessage? lastAction = null;

        foreach (var message in messages)
        {
            if (message is AssistantChatMessage assistant)
            {
                lastAssistant = assistant;
                foreach (var span in assistant.Items.OfType<AssistantChatMessageTextSpan>())
                {
                    var remaining = MaximumAnswerLength - answerBuilder.Length - (answerBuilder.Length > 0 ? 1 : 0);
                    if (remaining <= 0)
                    {
                        break;
                    }

                    var text = span.ContentMarkdownBuilder.GetPrefix(remaining);
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        continue;
                    }

                    if (answerBuilder.Length > 0)
                    {
                        answerBuilder.Append(' ');
                    }

                    answerBuilder.Append(text);
                }
            }
            else if (message is ActionChatMessage action)
            {
                lastAction = action;
            }
        }

        var answer = FormatPlainText(answerBuilder.ToString());
        var hasAnswer = !string.IsNullOrWhiteSpace(answer);
        var (status, isError) = GetStatus(lastAssistant, hasAnswer);
        if (lastAssistant is null && lastAction is not null)
        {
            status = lastAction.ErrorMessageKey?.ToString() ?? lastAction.HeaderKey?.ToString();
            isError = lastAction.ErrorMessageKey is not null;
        }

        return new ChatTurnPreviewSnapshot(question, answer, status, isError);
    }

    /// <summary>
    /// Computes the trailing activity, error, or waiting status line for an assistant message.
    /// </summary>
    public static (string? Text, bool IsError) GetStatus(AssistantChatMessage? assistant, bool hasAnswer)
    {
        if (assistant is null) return (null, false);
        if (assistant.ErrorMessageKey is { } error) return (error.ToString().TruncateUtf16(MaximumStatusLength), true);

        var lastSpan = default(AssistantChatMessageSpan);
        for (var index = assistant.Items.Count - 1; index >= 0; index--)
        {
            var candidate = assistant.Items[index];
            if (candidate is AssistantChatMessageTextSpan { HasOutputContent: false })
            {
                continue;
            }

            lastSpan = candidate;
            break;
        }

        if (lastSpan is AssistantChatMessageFunctionCallSpan functions)
        {
            var call = functions.Items.AsValueEnumerable().LastOrDefault();
            if (call?.ErrorMessageKey is { } callError) return (callError.ToString().TruncateUtf16(MaximumStatusLength), true);
            var header = call?.HeaderKey?.ToString() ?? LocaleKey.ChatTurnPreview_ToolActivity.I18N();
            return (FormatActivityStatus(header, assistant.IsBusy), false);
        }

        if (lastSpan is AssistantChatMessageReasoningSpan)
        {
            return (FormatActivityStatus(LocaleKey.ChatMessageControl_Assistant_Reasoning.I18N(), assistant.IsBusy), false);
        }

        if (lastSpan is AssistantChatMessageImageSpan)
        {
            return (LocaleKey.Modalities_Image.I18N(), false);
        }

        if (lastSpan is AssistantChatMessageTextSpan && hasAnswer) return (null, false);
        return (
            assistant.IsBusy ? LocaleKey.ChatTurnPreview_Waiting.I18N() : LocaleKey.ChatPresentationRowPresenter_NoResponse.I18N(),
            false);
    }

    private static string FormatActivityStatus(string header, bool isBusy) => isBusy
        ? header
        : new StringBuilder(header).Append('\n').Append(LocaleKey.ChatPresentationRowPresenter_NoResponse.I18N()).ToString();
}
