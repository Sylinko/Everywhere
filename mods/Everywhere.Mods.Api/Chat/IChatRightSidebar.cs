using Avalonia.Controls;
using Everywhere.I18N;
using Tabler.Avalonia;

namespace Everywhere.Mods.Api;

/// <summary>
/// Describes a tab hosted inside the right-hand multi-tab workspace sidebar of <see cref="Everywhere.Views.ChatWindow"/>.
/// </summary>
/// <param name="Id">Unique tab identifier (conventionally <c>&lt;modId&gt;.tab.&lt;name&gt;</c>).</param>
/// <param name="TitleKey">Localized tab header title.</param>
/// <param name="ViewFactory">Lazy factory producing the tab's content view and optional cleanup lease.</param>
/// <param name="IconKind">Optional Tabler icon displayed before the tab title.</param>
/// <param name="IconFactory">Optional custom icon factory overriding <paramref name="IconKind"/>.</param>
/// <param name="IsClosable">
/// Whether the user can close the tab via its close button or middle-click. Closing a closable tab tears
/// down its realized view lease while keeping any matching template available on the start page.
/// </param>
/// <param name="KeepAliveWhenInactive">
/// Whether the realized view lease should stay alive when switching tabs or collapsing the drawer
/// (useful for stateful terminals or WebViews); when <see langword="false"/>, the lease is disposed lazily.
/// </param>
/// <param name="ShouldAutoOpenInExpanded">
/// Requests opening the right sidebar automatically when entering <see cref="Everywhere.Views.ChatWindowMorphology.Expanded"/>
/// if permitted by user settings.
/// </param>
/// <param name="Order">Sort key among tabs in the strip.</param>
public sealed record ChatRightSidebarTabDescriptor(
    string Id,
    IDynamicLocaleKey TitleKey,
    Func<ChatSurfaceContext, ChatSurfaceViewLease> ViewFactory,
    TablerIconKind? IconKind = null,
    Func<ChatSurfaceContext, Control?>? IconFactory = null,
    bool IsClosable = true,
    bool KeepAliveWhenInactive = false,
    bool ShouldAutoOpenInExpanded = false,
    int Order = 0);

/// <summary>
/// Describes a reusable tab factory listed on the start page that opens when the user clicks <c>+</c>.
/// </summary>
/// <param name="TemplateId">Unique template identifier.</param>
/// <param name="TitleKey">Localized template title on the start page.</param>
/// <param name="CreateTab">Factory returning a tab descriptor whenever the user invokes the template.</param>
/// <param name="IconKind">Optional Tabler icon displayed beside the template title.</param>
/// <param name="IconFactory">Optional custom icon factory overriding <paramref name="IconKind"/>.</param>
/// <param name="Order">Sort key among templates on the start page.</param>
public sealed record ChatRightSidebarTabTemplate(
    string TemplateId,
    IDynamicLocaleKey TitleKey,
    Func<ChatRightSidebarTabDescriptor> CreateTab,
    TablerIconKind? IconKind = null,
    Func<ChatSurfaceContext, Control?>? IconFactory = null,
    int Order = 0);

/// <summary>
/// Lightweight snapshot describing an open tab in <see cref="IChatRightSidebar"/>.
/// </summary>
/// <param name="Id">Unique tab identifier.</param>
/// <param name="TitleKey">Localized tab header title.</param>
/// <param name="IsClosable">Whether the tab can be closed by the user.</param>
/// <param name="IsActive">Whether this tab is currently selected in the right sidebar.</param>
public sealed record ChatRightSidebarTabInfo(
    string Id,
    IDynamicLocaleKey TitleKey,
    bool IsClosable,
    bool IsActive);

/// <summary>
/// Manages the multi-tab workbench hosted inside the full-height right sidebar of <see cref="Everywhere.Views.ChatWindow"/>.
/// </summary>
public interface IChatRightSidebar
{
    /// <summary>
    /// Gets or sets whether the right sidebar drawer is currently open.
    /// </summary>
    bool IsOpened { get; set; }

    /// <summary>
    /// Gets the identifier of the currently active right sidebar tab, or <see langword="null"/> when empty.
    /// </summary>
    string? ActiveTabId { get; }

    /// <summary>
    /// Gets the ordered snapshot of currently registered tabs.
    /// </summary>
    IReadOnlyList<ChatRightSidebarTabInfo> Tabs { get; }

    /// <summary>
    /// Occurs on the UI thread when <see cref="IsOpened"/> changes.
    /// </summary>
    event EventHandler<bool>? IsOpenedChanged;

    /// <summary>
    /// Occurs on the UI thread when <see cref="ActiveTabId"/> changes.
    /// </summary>
    event EventHandler<string?>? ActiveTabChanged;

    /// <summary>
    /// Occurs on the UI thread when a closable tab is closed via UI interaction or <see cref="CloseTab"/>.
    /// </summary>
    event EventHandler<string>? TabClosed;

    /// <summary>
    /// Registers and opens a tab in the right sidebar, or activates it if a tab with the same
    /// <see cref="ChatRightSidebarTabDescriptor.Id"/> is already open.
    /// Disposing the returned handle closes and removes the tab cleanly.
    /// </summary>
    /// <param name="tab">Tab descriptor and content view factory.</param>
    /// <param name="shouldActivate">
    /// <see langword="true"/> to activate this tab and open the right sidebar drawer immediately across
    /// both Compact and Expanded morphologies; <see langword="false"/> to register the tab lazily without
    /// opening the drawer (while still honoring <see cref="ChatRightSidebarTabDescriptor.ShouldAutoOpenInExpanded"/>).
    /// </param>
    /// <returns>An opaque handle that removes the tab and disposes its view lease when disposed.</returns>
    IDisposable OpenTab(ChatRightSidebarTabDescriptor tab, bool shouldActivate = true);

    /// <summary>
    /// Activates an existing open tab and ensures the right sidebar drawer is opened.
    /// </summary>
    /// <param name="tabId">Identifier of the tab to activate.</param>
    /// <returns><see langword="true"/> if the tab existed; otherwise <see langword="false"/>.</returns>
    bool ActivateTab(string tabId);

    /// <summary>
    /// Closes a closable open tab by identifier and tears down its realized view lease.
    /// </summary>
    /// <param name="tabId">Identifier of the tab to close.</param>
    /// <returns><see langword="true"/> if the tab was found and closed; otherwise <see langword="false"/>.</returns>
    bool CloseTab(string tabId);

    /// <summary>
    /// Registers a template on the right sidebar's start page without opening a tab.
    /// </summary>
    /// <param name="template">Template descriptor and tab factory.</param>
    /// <returns>An opaque handle that removes the template and any tabs created from it when disposed.</returns>
    IDisposable RegisterTabTemplate(ChatRightSidebarTabTemplate template);
}
