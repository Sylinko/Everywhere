namespace Everywhere.Messages;

/// <summary>
/// Requests navigation in the main window.
/// </summary>
/// <remarks>
/// This message only navigates an existing main view; it does not create, show, or activate its window.
/// Callers outside the main window should send a <see cref="ShowWindowMessage"/> with a route instead.
///
/// String routes intentionally behave like browser paths. The first path segments
/// match main navigation items by route key; remaining segments are passed to the
/// target view model through <c>ReactiveViewModelBase.OnNavigatedToAsync</c>.
/// </remarks>
public sealed record MainViewNavigateMessage(object Route, bool PreferGoBack = false)
{
    /// <summary>
    /// Route key for the home page. Kept as the class-name key for compatibility.
    /// </summary>
    public const string HomePageRoute = "HomePage";

    /// <summary>
    /// Route key for the custom assistant page. Kept as the class-name key for compatibility.
    /// </summary>
    public const string CustomAssistantPageRoute = "CustomAssistantPage";

    /// <summary>
    /// Route key for the integrations &amp; permissions page. Kept as the class-name key for compatibility.
    /// </summary>
    public const string ChatPluginPageRoute = "ChatPluginPage";

    /// <summary>
    /// Route key for the prompt page. Kept as the class-name key for compatibility.
    /// </summary>
    public const string PromptPageRoute = "PromptPage";

    /// <summary>
    /// Route key for the skill page. Kept as the class-name key for compatibility.
    /// </summary>
    public const string SkillPageRoute = "SkillPage";

    /// <summary>
    /// Route key for the mod marketplace page. Kept as the class-name key for compatibility.
    /// </summary>
    public const string ModPageRoute = "ModPage";

    /// <summary>
    /// Route key for the settings page. Kept as the class-name key for compatibility.
    /// </summary>
    public const string SettingsPageRoute = "SettingsPage";

    /// <summary>
    /// Route key for the built-in change log page.
    /// </summary>
    public const string ChangeLogRoute = "ChangeLog";

    /// <summary>
    /// Route key for the built-in chat cloud sync page.
    /// </summary>
    public const string ChatSyncPageRoute = "ChatSyncPage";

    /// <summary>
    /// Tab route segment selecting a custom assistant's model provider settings.
    /// </summary>
    public const string CustomAssistantProviderTab = "provider";

    /// <summary>
    /// Tab route segment selecting a custom assistant's system prompt settings.
    /// </summary>
    public const string CustomAssistantPromptTab = "prompt";

    /// <summary>
    /// Tab route segment selecting a custom assistant's tool settings.
    /// </summary>
    public const string CustomAssistantToolsTab = "tools";

    /// <summary>
    /// Tab route segment selecting a custom assistant's advanced settings.
    /// </summary>
    public const string CustomAssistantAdvancedTab = "advanced";

    /// <summary>
    /// Builds a route that opens the custom assistant page and selects the assistant
    /// and optionally one of its configuration tabs.
    /// </summary>
    public static string ToCustomAssistant(Guid assistantId, string? tab = null) =>
        string.IsNullOrWhiteSpace(tab)
            ? $"{CustomAssistantPageRoute}/{Uri.EscapeDataString(assistantId.ToString("D"))}"
            : $"{CustomAssistantPageRoute}/{Uri.EscapeDataString(assistantId.ToString("D"))}/{Uri.EscapeDataString(tab)}";

    /// <summary>
    /// Builds a route that opens the future Prompt Manager page and selects the prompt.
    /// </summary>
    public static string ToPrompt(Guid promptId) =>
        $"{PromptPageRoute}/{Uri.EscapeDataString(promptId.ToString("D"))}";

    /// <summary>
    /// Builds a route that opens the mod marketplace page and displays details for <paramref name="modId"/>.
    /// </summary>
    public static string ToMod(string modId) =>
        $"{ModPageRoute}/{Uri.EscapeDataString(modId)}";
}