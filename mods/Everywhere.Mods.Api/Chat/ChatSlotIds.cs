namespace Everywhere.Mods.Api;

/// <summary>
/// Defines canonical v1 zone identifiers, sub-menu/flyout extension points, and built-in slot identifiers
/// hosted by <see cref="Everywhere.Views.ChatWindow"/> and managed by <c>everywhere.api</c>.
/// </summary>
public static class ChatSlotIds
{
    /// <summary>
    /// Chrome-style managed TitleBar extension zone (<c>🧩</c> overflow drawer + persisted user pinning).
    /// </summary>
    public const string TitleBarExtensions = "titlebar.extensions";

    /// <summary>
    /// Center conversation TitleBar actions zone (hosts session title, software update, and temporary chat toggle).
    /// </summary>
    public const string TitleBarActions = "titlebar.actions";

    /// <summary>
    /// Left sidebar top vertical action zone below the sidebar drag header (hosts the full-width new-chat action).
    /// </summary>
    public const string LeftSidebarHeader = "left-sidebar.header";

    /// <summary>
    /// Full-height left sidebar main content zone (conversation history and registered left-sidebar navigation panels).
    /// </summary>
    public const string LeftSidebarContent = "left-sidebar.content";

    /// <summary>
    /// Left sidebar vertical bottom utility footer zone (hosts built-in Settings shortcut and stacked mod actions).
    /// </summary>
    public const string LeftSidebarFooter = "left-sidebar.footer";

    /// <summary>
    /// Multi-tab strip host in the top 44px bar of the right sidebar drawer.
    /// </summary>
    public const string RightSidebarTabs = "right-sidebar.tabs";

    /// <summary>
    /// Right sidebar top header toolbar zone between the tab strip and the top-right window controls.
    /// </summary>
    public const string RightSidebarActions = "right-sidebar.actions";

    /// <summary>
    /// Right sidebar vertical bottom utility footer zone (automatically collapses when empty).
    /// </summary>
    public const string RightSidebarFooter = "right-sidebar.footer";

    /// <summary>
    /// Non-blocking overlay host over the center chat message stage (<c>CenterConversationPanel</c>).
    /// </summary>
    public const string StageOverlay = "stage.overlay";

    /// <summary>
    /// Vertical footer stack rendered beneath the starter strategies inside the blank-chat empty state.
    /// Automatically collapses when empty.
    /// </summary>
    public const string EmptyStateFooter = "empty-state.footer";

    /// <summary>
    /// Assistant turn row footer zone inside the chat transcript.
    /// </summary>
    public const string TranscriptMessageFooter = "transcript.message.footer";

    /// <summary>
    /// Composer context/queue banner stack directly above the input box (<c>InputPanel</c>).
    /// </summary>
    public const string ComposerAbove = "composer.above";

    /// <summary>
    /// Composer bottom-left toolbar zone.
    /// </summary>
    public const string ComposerLeading = "composer.leading";

    /// <summary>
    /// Built-in attachment picker menu popup hosted by <see cref="BuiltInComposerAttachments"/>.
    /// </summary>
    public const string ComposerAttachmentsMenu = "composer.attachments.menu";

    /// <summary>
    /// Composer bottom-right action/meter zone.
    /// </summary>
    public const string ComposerTrailing = "composer.trailing";

    /// <summary>
    /// Built-in context usage flyout content hosted by <see cref="BuiltInComposerContextUsage"/>.
    /// </summary>
    public const string ComposerContextUsageFlyout = "composer.context-usage.flyout";

    /// <summary>
    /// Built-in conversation title text block in the center TitleBar.
    /// </summary>
    public const string BuiltInTitleBarTitle = "builtin.titlebar.title";

    /// <summary>
    /// Built-in software update TitleBar button slot.
    /// </summary>
    public const string BuiltInTitleBarUpdate = "builtin.titlebar.update";

    /// <summary>
    /// Built-in temporary chat toggle TitleBar button slot.
    /// </summary>
    public const string BuiltInTitleBarTemporary = "builtin.titlebar.temporary";

    /// <summary>
    /// Built-in topmost window pin toggle button slot in the top-right window controls.
    /// </summary>
    public const string BuiltInTitleBarPin = "builtin.titlebar.pin";

    /// <summary>
    /// Built-in floating left sidebar toggle button slot.
    /// </summary>
    public const string BuiltInLeftSidebarToggle = "builtin.left-sidebar.toggle";

    /// <summary>
    /// Built-in create new chat button slot inside <see cref="LeftSidebarHeader"/>.
    /// </summary>
    public const string BuiltInLeftSidebarNewChat = "builtin.left-sidebar.new-chat";

    /// <summary>
    /// Built-in conversation history navigation tab slot inside <see cref="LeftSidebarContent"/>.
    /// </summary>
    public const string BuiltInLeftSidebarHistory = "builtin.left-sidebar.history";

    /// <summary>
    /// Built-in Settings button slot inside <see cref="LeftSidebarFooter"/>.
    /// </summary>
    public const string BuiltInLeftSidebarSettings = "builtin.left-sidebar.settings";

    /// <summary>
    /// Built-in right sidebar drawer toggle button slot in the top-right window controls.
    /// </summary>
    public const string BuiltInRightSidebarToggle = "builtin.right-sidebar.toggle";

    /// <summary>
    /// Built-in composer attachments flyout button slot.
    /// </summary>
    public const string BuiltInComposerAttachments = "builtin.composer.attachments";

    /// <summary>
    /// Built-in composer assistant selector slot.
    /// </summary>
    public const string BuiltInComposerAssistant = "builtin.composer.assistant";

    /// <summary>
    /// Built-in composer tool-approval mode selector slot.
    /// </summary>
    public const string BuiltInComposerApproval = "builtin.composer.approval";

    /// <summary>
    /// Built-in pick visual element attachment menu item slot.
    /// </summary>
    public const string BuiltInAttachmentsVisualElement = "builtin.attachments.visual-element";

    /// <summary>
    /// Built-in screenshot capture attachment menu item slot.
    /// </summary>
    public const string BuiltInAttachmentsScreenshot = "builtin.attachments.screenshot";

    /// <summary>
    /// Built-in clipboard paste attachment menu item slot.
    /// </summary>
    public const string BuiltInAttachmentsClipboard = "builtin.attachments.clipboard";

    /// <summary>
    /// Built-in file attachment menu item slot.
    /// </summary>
    public const string BuiltInAttachmentsFile = "builtin.attachments.file";

    /// <summary>
    /// Built-in composer context usage gauge button slot.
    /// </summary>
    public const string BuiltInComposerContextUsage = "builtin.composer.context-usage";

    /// <summary>
    /// Built-in composer primary submit/queue/steer slot.
    /// </summary>
    public const string BuiltInComposerSubmit = "builtin.composer.submit";

    /// <summary>
    /// Built-in composer cancel/stop generation slot.
    /// </summary>
    public const string BuiltInComposerStop = "builtin.composer.stop";

    /// <summary>
    /// Built-in context usage flyout summary statistics section slot.
    /// </summary>
    public const string BuiltInContextUsageSummary = "builtin.context-usage.summary";

    /// <summary>
    /// Built-in context usage flyout manual compact action button slot.
    /// </summary>
    public const string BuiltInContextUsageCompact = "builtin.context-usage.compact";

    /// <summary>
    /// Built-in transcript turn token/speed statistics text block slot.
    /// </summary>
    public const string BuiltInTranscriptStatistics = "builtin.transcript.statistics";

    /// <summary>
    /// Built-in transcript branch choice selector slot.
    /// </summary>
    public const string BuiltInTranscriptBranchNav = "builtin.transcript.branch-nav";

    /// <summary>
    /// Built-in transcript retry turn action button slot.
    /// </summary>
    public const string BuiltInTranscriptRetry = "builtin.transcript.retry";

    /// <summary>
    /// Built-in transcript copy turn response button slot.
    /// </summary>
    public const string BuiltInTranscriptCopy = "builtin.transcript.copy";

    /// <summary>
    /// Built-in blank-chat empty state view hosted when the active conversation has no messages.
    /// </summary>
    public const string BuiltInEmptyState = "builtin.empty-state";

    /// <summary>
    /// Built-in hero avatar control (<c>Evy</c>) inside the blank-chat empty state.
    /// Replacements inherit the surrounding <c>MotionPanel</c> size and position transitions.
    /// </summary>
    public const string BuiltInEmptyStateAvatar = "builtin.empty-state.avatar";

    /// <summary>
    /// Built-in starter strategies <c>ItemsControl</c> inside the blank-chat empty state.
    /// </summary>
    public const string BuiltInEmptyStateStrategies = "builtin.empty-state.strategies";
}
