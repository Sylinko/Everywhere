using Everywhere.Chat.Plugins;
using Everywhere.StrategyEngine.Conditions;
using Tabler.Avalonia;

namespace Everywhere.StrategyEngine.BuiltIn;

/// <summary>
/// Provides blank-chat starter strategies when no attachments are present and handles
/// direct interactive activation for picking screen context.
/// </summary>
public sealed class EmptyStateStrategyProvider() : BuiltInStrategyProvider("empty-state"), IStrategyHook
{
    /// <summary>
    /// Namespace-qualified strategy identifier for interactive visual element pickup.
    /// </summary>
    public const string PickVisualElementStrategyId = "builtin.pick-visual-element";

    private static readonly IStrategyCondition NoAttachmentsCondition = new NotCondition
    {
        Inner = new HasAttachmentsCondition { MinCount = 1 }
    };

    /// <inheritdoc />
    public override IEnumerable<Strategy> GetStrategies() =>
    [
        new()
        {
            Id = "create-mod",
            NameKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_EmptyState_CreateModCommand_Name),
            DescriptionKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_EmptyState_CreateModCommand_Description),
            ArgumentHintKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_EmptyState_CreateModCommand_ArgumentHint),
            Icon = TablerIconKind.Puzzle,
            Priority = 40,
            Condition = NoAttachmentsCondition,
            Body =
                """
                You are an Everywhere Mod development assistant.
                First, read the `everywhere-mod` skill so you follow Everywhere's official SDK, architecture, ShadUI styling, and hot-unload guidelines.
                Check whether the Mod Creator tools (`manage_mod_dev_host` and `manage_mod`) are available in your tool list. If they are missing, kindly guide the user to open the Everywhere main window -> Mods -> Discover, install and enable "Mod Creator" (`everywhere.creator`), and make sure it is enabled in the active assistant's tool settings before continuing.
                Help the user design, scaffold, build, debug in an isolated Mod Dev Host, or package a custom Everywhere mod.
                If the user has not yet described what they want their mod to do, ask concise clarifying questions to align on scope and behavior.
                """
        },
        new()
        {
            Id = "web-research",
            NameKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_EmptyState_WebResearchCommand_Name),
            DescriptionKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_EmptyState_WebResearchCommand_Description),
            ArgumentHintKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_EmptyState_WebResearchCommand_ArgumentHint),
            Icon = TablerIconKind.WorldSearch,
            Priority = 30,
            Condition = CompositeCondition.And(
                NoAttachmentsCondition,
                new PluginEnabledCondition { PluginKey = "builtin.web" }),
            ToolPatternRulesets = new ToolPatternRulesets(1)
            {
                { "builtin.web", new ToolFunctionPatternRulesets { { "*", true } } }
            },
            Body =
                """
                You are a thorough research assistant.
                Use the available web tools to search for reliable, up-to-date information on the user's topic.
                Synthesize the findings into a clear, structured summary and cite the key sources.
                If the user has not yet specified a topic, ask what they would like to research.
                """
        },
        new()
        {
            Id = "local-files",
            NameKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_EmptyState_LocalFilesCommand_Name),
            DescriptionKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_EmptyState_LocalFilesCommand_Description),
            ArgumentHintKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_EmptyState_LocalFilesCommand_ArgumentHint),
            Icon = TablerIconKind.FolderSearch,
            Priority = 20,
            Condition = CompositeCondition.And(
                NoAttachmentsCondition,
                new PluginEnabledCondition { PluginKey = "builtin.file_system" }),
            Body =
                """
                You are a capable local file and document assistant.
                Help the user inspect, analyze, summarize, edit, or organize local files, folders, and documents using the available file tools.
                Confirm destructive or bulk changes before making them.
                If the user has not attached files or provided a path yet, ask which files or folder they want to work with.
                """
        },
        new()
        {
            Id = "pick-visual-element",
            NameKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_EmptyState_PickVisualElementCommand_Name),
            DescriptionKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_EmptyState_PickVisualElementCommand_Description),
            Icon = TablerIconKind.ScanEye,
            Priority = 10,
            Condition = NoAttachmentsCondition
        }
    ];

    /// <inheritdoc />
    public ValueTask OnActivateAsync(
        Strategy strategy,
        IStrategyActivationContext context,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(strategy.Id, PickVisualElementStrategyId, StringComparison.Ordinal))
        {
            return ValueTask.CompletedTask;
        }

        context.IsHandled = true;
        return new ValueTask(context.PickVisualElementAsync(cancellationToken));
    }
}
