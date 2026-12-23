using Everywhere.AI;
using Everywhere.Modding.Abstractions;

namespace Everywhere.Chat.Plugins;

/// <summary>
/// Defines well-known evaluation priorities for <see cref="IChatToolRulesetContributor"/> entries.
/// Later contributors override rules returned by earlier contributors.
/// </summary>
public static class ChatToolRulesetOrder
{
    /// <summary>
    /// Built-in custom assistant tool enablement rules.
    /// </summary>
    public const int Assistant = -300;

    /// <summary>
    /// Built-in strategy-scoped tool rules from the active turn's <see cref="UserStrategyChatMessage"/>.
    /// </summary>
    public const int Strategy = -200;

    /// <summary>
    /// Default order for mod-contributed tool rulesets.
    /// </summary>
    public const int Default = 0;

    /// <summary>
    /// Built-in context-level restrictions (such as nested subagent recursion limits).
    /// </summary>
    public const int ContextRestriction = 1000;
}

/// <summary>
/// Supplies the active execution context when building the effective <see cref="IToolRulesets"/> pipeline for a run.
/// </summary>
public sealed record ChatToolRulesetContext(
    AssistantConfiguration Configuration,
    ChatContext ChatContext,
    ChatMessageNode OwnerNode,
    CustomAssistant? CustomAssistant
)
{
    /// <summary>
    /// Gets the initiating user message for the owning turn, if present.
    /// </summary>
    public UserChatMessage? UserMessage => OwnerNode.Turn?.UserNode.Message as UserChatMessage;
}

/// <summary>
/// Contributes an optional <see cref="IToolRulesets"/> source to the chat tool enablement pipeline.
/// </summary>
public interface IChatToolRulesetContributor
{
    /// <summary>
    /// Gets the evaluation order in the pipeline. Later contributors override earlier ones.
    /// </summary>
    int Order => ChatToolRulesetOrder.Default;

    /// <summary>
    /// Returns the ruleset to contribute for <paramref name="context"/>, or <see langword="null"/> to abstain.
    /// </summary>
    IToolRulesets? GetRulesets(ChatToolRulesetContext context);
}

/// <summary>
/// Manages built-in and mod-contributed <see cref="IChatToolRulesetContributor"/> entries with clean hot-unload reversal.
/// </summary>
public interface IChatToolRulesetRegistry
{
    /// <summary>
    /// Registers a contributor for the owning mod activation. Register the returned handle with
    /// <see cref="IModContext.Register(object)"/> so hot unload removes it cleanly.
    /// </summary>
    IAsyncDisposable Register(IModContext context, IChatToolRulesetContributor contributor);

    /// <summary>
    /// Registers a delegate-based contributor for the owning mod activation.
    /// </summary>
    IAsyncDisposable Register(
        IModContext context,
        Func<ChatToolRulesetContext, IToolRulesets?> provider,
        int order = ChatToolRulesetOrder.Default);

    /// <summary>
    /// Evaluates built-in and active mod contributors in order and returns the composed <see cref="IToolRulesets"/> pipeline.
    /// </summary>
    IToolRulesets BuildRulesets(ChatToolRulesetContext context);
}
