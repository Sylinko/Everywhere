using Everywhere.StrategyEngine.Conditions;
using Tabler.Avalonia;

namespace Everywhere.StrategyEngine.BuiltIn;

/// <summary>
/// Global strategy that provides always-available commands when the user has attached context.
/// These commands work regardless of specific attachment type and have lower priority.
/// </summary>
public sealed class GlobalStrategyProvider() : BuiltInStrategyProvider("global")
{
    private static readonly IStrategyCondition RequireAttachmentCondition = new HasAttachmentsCondition { MinCount = 1 };

    public override IEnumerable<Strategy> GetStrategies() =>
    [
        // "What is this?" - Universal explanation command
        new()
        {
            Id = "what-is-this",
            NameKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_Global_WhatIsThisCommand_Name),
            DescriptionKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_Global_WhatIsThisCommand_Description),
            Icon = TablerIconKind.InfoCircle,
            Priority = -100,
            Condition = RequireAttachmentCondition,
            Body =
                """
                You are a helpful assistant that explains things clearly and concisely.
                The user has selected something and wants to understand what it is.
                Provide a clear, informative explanation appropriate to the context.
                If it's code, explain what it does.
                If it's text, summarize or explain its meaning.
                If it's a UI element, describe its purpose and how to use it.
                """
        },

        // "Summarize" - Universal summarization command
        new()
        {
            Id = "summarize",
            NameKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_Global_SummarizeCommand_Name),
            DescriptionKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_Global_SummarizeCommand_Description),
            Icon = TablerIconKind.FileText,
            Priority = -90,
            Condition = RequireAttachmentCondition,
            Body =
                """
                You are a helpful assistant that creates clear, concise summaries.
                Summarize the provided content, highlighting the key points.
                Be concise but comprehensive.
                Use bullet points for multiple items when appropriate.
                """
        },

        // "Help me with this" - Open-ended assistance
        new()
        {
            Id = "help",
            NameKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_Global_HelpCommand_Name),
            DescriptionKey = new DynamicLocaleKey(LocaleKey.Strategy_BuiltIn_Global_HelpCommand_Description),
            Icon = TablerIconKind.Sparkles,
            Priority = -80,
            Condition = RequireAttachmentCondition,
            Body =
                """
                You are a helpful AI assistant.
                The user needs help with something they're currently looking at or working on.
                Analyze the context and provide relevant assistance.
                Ask clarifying questions if needed to better understand their needs.
                """
        }
    ];
}
