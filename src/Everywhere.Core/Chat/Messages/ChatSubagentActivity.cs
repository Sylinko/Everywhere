using Everywhere.Chat.Plugins;
using Everywhere.Harness;
using SubagentAction = Everywhere.Chat.Plugins.BuiltIn.EssentialPlugin.SubagentAction;

namespace Everywhere.Chat;

/// <summary>
/// The name belongs to the current branch, but the prompt and reply belong to this call.
/// Never substitute the child's latest reply for an earlier invocation or a background receipt.
/// </summary>
internal sealed class ChatSubagentActivity : ChatPluginActivityPreview
{
    public IDynamicLocaleKey HeaderKey { get; }

    public ChatMetadata? Agent { get; }

    public string? Title { get; }

    public bool HasDetails => _result is not null || _action != SubagentAction.Stop && _arguments.ContainsKey("prompt");

    public IDynamicLocaleKey? ErrorKey { get; }

    // The details template is only realized on expansion. Leave large arguments and spilled
    // previews alone until then, including when replaying an old conversation.
    public IReadOnlyList<Detail> Details
    {
        get
        {
            var details = new List<Detail>(2);
            if (_action != SubagentAction.Stop && _arguments.TryGetValue("prompt", out var prompt))
            {
                var label = _action == SubagentAction.Spawn ? LocaleKey.ChatSubagentActivity_Task : LocaleKey.ChatSubagentActivity_Message;
                AddText(label, prompt?.ToString());
            }

            if (ErrorKey is not null || _result is null) return details;

            var output = _result.Result is ToolContentResult rich
                ? rich.FormatNotificationText(_result.Files)
                : _result.Result?.ToString();

            if (GetReceiptKey(output) is { } key)
            {
                details.Add(new Detail(null, new DynamicLocaleKey(key), false));
            }
            else
            {
                var label = _action == SubagentAction.Continue ? LocaleKey.ChatSubagentActivity_Reply : LocaleKey.ChatSubagentActivity_Result;
                AddText(label, StripIdentifier(output));
            }

            return details;

            void AddText(string label, string? value)
            {
                if (string.IsNullOrWhiteSpace(value)) return;

                var text = ToolCallPresentationFormatter.TruncateMultiline(
                    value,
                    ToolCallPresentationFormatter.MaxFormattedChars,
                    out var isTruncated);
                details.Add(new Detail(new DynamicLocaleKey(label), new DirectLocaleKey(text), isTruncated));
            }
        }
    }

    private readonly SubagentAction _action;
    private readonly IReadOnlyDictionary<string, object?> _arguments;
    private readonly ToolResultRecord? _result;
    private readonly Guid? _agentId;

    private ChatSubagentActivity(
        FunctionCallChatMessage message,
        SubagentAction action,
        IReadOnlyDictionary<string, object?> arguments)
    {
        _action = action;
        _arguments = arguments;
        _result = message.Results is [var result] ? result : null;
        HeaderKey = new DynamicLocaleKey(action switch
        {
            SubagentAction.Spawn => LocaleKey.ChatSubagentActivity_Spawn,
            SubagentAction.Continue => LocaleKey.ChatSubagentActivity_Continue,
            _ => LocaleKey.ChatSubagentActivity_Stop
        });

        // A stop request has no child turn, and a continuation can still be queued.
        _agentId = message.DisplayBlocks.AsValueEnumerable()
            .OfType<ChatPluginSubagentReferenceBlock>()
            .FirstOrDefault()?.AgentId;
        if (_agentId is null &&
            action != SubagentAction.Spawn &&
            arguments.TryGetValue("agentId", out var value) &&
            Guid.TryParse(value?.ToString(), out var id))
        {
            _agentId = id;
        }

        if (_agentId is { } agentId &&
            message.Owner?.Data is { } parent &&
            parent.Subagents.TryGetValue(agentId, out var child) &&
            parent.IsSubagentOnCurrentBranch(child))
        {
            Agent = child.Metadata;
        }

        Title = Agent?.Topic;
        if (Title is null && action == SubagentAction.Spawn && arguments.TryGetValue("title", out var title))
        {
            Title = title?.ToString();
        }

        if (_result?.Result is not ToolContentResult { IsError: true, Blocks: [ToolContentBlock.Text error] }) return;

        if (error.Value == $"agentId: {_agentId:D} is not available on this conversation branch.")
        {
            ErrorKey = new DynamicLocaleKey(LocaleKey.ChatSubagentActivity_Unavailable);
        }
        else if (error.Value == $"agentId: {_agentId:D} is already running. Wait for completion or request stop before continuing.")
        {
            ErrorKey = new DynamicLocaleKey(LocaleKey.ChatSubagentActivity_Busy);
        }
    }

    public static ChatSubagentActivity? TryCreate(FunctionCallChatMessage message)
    {
        if (message.Calls is not [{ PluginName: "builtin.essential", FunctionName: "manage_subagent", Arguments: { } arguments }] ||
            !arguments.TryGetValue("action", out var value) ||
            !Enum.TryParse<SubagentAction>(value?.ToString(), true, out var action) ||
            !Enum.IsDefined(action))
        {
            return null;
        }

        return new ChatSubagentActivity(message, action, arguments);
    }

    private string? GetReceiptKey(string? output)
    {
        if (output is null || _result?.Result is ToolContentResult { IsError: true }) return null;

        if (output.StartsWith("Tool call queued (job_id: ", StringComparison.Ordinal))
        {
            return LocaleKey.ChatSubagentActivity_Queued;
        }

        if (output.StartsWith("The tool call 'manage_subagent' moved to background execution (job_id: ", StringComparison.Ordinal))
        {
            return LocaleKey.ChatSubagentActivity_Background;
        }

        if (_action != SubagentAction.Stop) return null;
        if (output == $"Subagent {_agentId:D} is not running.") return LocaleKey.ChatSubagentActivity_NotRunning;
        return output.StartsWith($"Stop requested for agentId: {_agentId:D} (job_id: ", StringComparison.Ordinal)
            ? LocaleKey.ChatSubagentActivity_StopRequested
            : null;
    }

    private string? StripIdentifier(string? output)
    {
        if (output is null || _agentId is null) return output;

        // Only the tool's own envelope is hidden. An agent may legitimately mention IDs in its text.
        var identifier = $"agentId: {_agentId:D}";
        var start = _result?.Result is ToolContentResult { Blocks: [ToolContentBlock.SpillOutput] }
            ? output.IndexOf('\n') + 1
            : 0;
        if (output.AsSpan(start).StartsWith(identifier + "\n", StringComparison.Ordinal))
        {
            return output.Remove(start, identifier.Length + 1);
        }

        if (_result?.Result is ToolContentResult { IsError: true } && output.EndsWith("\n" + identifier, StringComparison.Ordinal))
        {
            return output[..^(identifier.Length + 1)];
        }

        return output;
    }

    public sealed record Detail(IDynamicLocaleKey? LabelKey, IDynamicLocaleKey TextKey, bool IsTruncated);
}
