using Avalonia.Controls;

namespace Everywhere.Mods.Api;

/// <summary>
/// Provides the four-level reversible Chat UI extensibility contract managed on the Avalonia UI thread.
/// Disposing any returned handle deterministically reverses the corresponding registration.
/// </summary>
public interface IChatUIRegistry
{
    /// <summary>
    /// Level 1: Contributes an action or view into a zone such as <see cref="ChatSlotIds.TitleBarExtensions"/>,
    /// <see cref="ChatSlotIds.TitleBarActions"/>, <see cref="ChatSlotIds.ComposerLeading"/>,
    /// <see cref="ChatSlotIds.ComposerTrailing"/>, or <see cref="ChatSlotIds.TranscriptMessageFooter"/>.
    /// </summary>
    /// <param name="zoneId">Target canonical zone or custom projected zone identifier.</param>
    /// <param name="contribution">Contribution descriptor and factory.</param>
    /// <param name="placement">Optional ordering or relative anchor placement.</param>
    /// <returns>An opaque handle that removes the contribution when disposed.</returns>
    IDisposable Contribute(
        string zoneId,
        ChatContribution contribution,
        ChatSlotPlacement? placement = null);

    /// <summary>
    /// Level 2: Contributes a menu item to an extensible popup menu such as
    /// <see cref="ChatSlotIds.ComposerAttachmentsMenu"/>.
    /// </summary>
    /// <param name="menuSlotId">Target built-in menu slot identifier.</param>
    /// <param name="item">Menu item descriptor.</param>
    /// <param name="placement">Optional ordering or relative anchor placement.</param>
    /// <returns>An opaque handle that removes the menu item when disposed.</returns>
    IDisposable ContributeMenuItem(
        string menuSlotId,
        ChatMenuItemContribution item,
        ChatSlotPlacement? placement = null);

    /// <summary>
    /// Level 2: Contributes a custom section to an extensible flyout such as
    /// <see cref="ChatSlotIds.ComposerContextUsageFlyout"/>.
    /// </summary>
    /// <param name="flyoutSlotId">Target built-in flyout slot identifier.</param>
    /// <param name="section">Flyout section descriptor and lazy factory.</param>
    /// <param name="placement">Optional ordering or relative anchor placement.</param>
    /// <returns>An opaque handle that removes the flyout section when disposed.</returns>
    IDisposable ContributeFlyoutSection(
        string flyoutSlotId,
        ChatFlyoutSectionContribution section,
        ChatSlotPlacement? placement = null);

    /// <summary>
    /// Level 3: Pushes a priority-ranked visual override onto <paramref name="targetSlotId"/> while
    /// preserving the underlying host control and bindings for clean restoration when disposed.
    /// </summary>
    /// <param name="targetSlotId">Target built-in or contributed slot identifier.</param>
    /// <param name="overrideSpec">Override specification and priority rank.</param>
    /// <returns>An opaque handle that pops this override from the slot's stack when disposed.</returns>
    IDisposable OverrideSlot(
        string targetSlotId,
        ChatSlotOverride overrideSpec);

    /// <summary>
    /// Level 4: Registers a symmetric decorator invoked whenever <paramref name="targetSlotId"/> realizes
    /// a visible control on a matching surface.
    /// </summary>
    /// <param name="targetSlotId">Target built-in or contributed slot identifier.</param>
    /// <param name="decorator">Decorator callback returning a per-control cleanup lease.</param>
    /// <returns>An opaque handle that tears down active decorations and unregisters the decorator.</returns>
    IDisposable DecorateSlot(
        string targetSlotId,
        ChatSlotDecorator decorator);

    /// <summary>
    /// Registers a lazily instantiated navigation panel inside <see cref="ChatSlotIds.LeftSidebarContent"/>
    /// of <see cref="Everywhere.Views.ChatWindow"/>.
    /// </summary>
    /// <param name="descriptor">Left sidebar panel metadata and lazy view factory.</param>
    /// <returns>An opaque handle that removes the navigation tab and tears down any open view lease.</returns>
    IDisposable RegisterLeftSidebarPanel(ChatLeftSidebarPanelDescriptor descriptor);

    /// <summary>
    /// Returns the currently realized control for a built-in or primary-window contributed
    /// slot identifier, or <see langword="null"/> when no primary window is attached or the
    /// slot is not currently realized.
    /// </summary>
    /// <param name="slotId">Built-in slot ID or primary-window contribution ID.</param>
    Control? TryGetSlotControl(string slotId);

    /// <summary>
    /// Returns the host <see cref="Panel"/> in the primary <see cref="Everywhere.Views.ChatWindow"/>
    /// backing <paramref name="zoneId"/>, or <see langword="null"/> if no primary window is attached
    /// or the zone is not a panel-backed zone (for example <see cref="ChatSlotIds.TranscriptMessageFooter"/>).
    /// </summary>
    /// <param name="zoneId">Canonical zone identifier from <see cref="ChatSlotIds"/>.</param>
    Panel? TryGetZoneHost(string zoneId);
}
