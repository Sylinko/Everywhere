using Avalonia.Controls;
using Everywhere.I18N;
using Tabler.Avalonia;

namespace Everywhere.Mods.Api;

/// <summary>
/// Specifies how a contributed item is anchored relative to an existing built-in or mod slot.
/// </summary>
public enum ChatSlotRelativePosition
{
    /// <summary>
    /// Place according to explicit integer <see cref="ChatSlotPlacement.Order"/>.
    /// </summary>
    Default,

    /// <summary>
    /// Place immediately before <see cref="ChatSlotPlacement.TargetSlotId"/>.
    /// </summary>
    Before,

    /// <summary>
    /// Place immediately after <see cref="ChatSlotPlacement.TargetSlotId"/>.
    /// </summary>
    After
}

/// <summary>
/// Describes where a contributed item should be positioned inside its target zone or menu.
/// </summary>
/// <param name="Position">Anchoring mode.</param>
/// <param name="TargetSlotId">Target built-in or contributed slot identifier when using relative placement.</param>
/// <param name="Order">Tie-breaker sort key when multiple items share the same anchor or default placement.</param>
public sealed record ChatSlotPlacement(
    ChatSlotRelativePosition Position,
    string? TargetSlotId = null,
    int Order = 0)
{
    /// <summary>
    /// Gets the default placement (<c>Order = 0</c>).
    /// </summary>
    public static ChatSlotPlacement Default { get; } = new(ChatSlotRelativePosition.Default);

    /// <summary>
    /// Creates an order-based placement inside the zone.
    /// </summary>
    /// <param name="order">Sort key where smaller numbers appear earlier.</param>
    public static ChatSlotPlacement AtOrder(int order) =>
        new(ChatSlotRelativePosition.Default, null, order);

    /// <summary>
    /// Creates a placement anchored immediately before <paramref name="targetSlotId"/>.
    /// </summary>
    /// <param name="targetSlotId">Identifier of the anchor slot.</param>
    /// <param name="order">Tie-breaker sort key among multiple items placed before the same anchor.</param>
    public static ChatSlotPlacement Before(string targetSlotId, int order = 0) =>
        new(ChatSlotRelativePosition.Before, targetSlotId, order);

    /// <summary>
    /// Creates a placement anchored immediately after <paramref name="targetSlotId"/>.
    /// </summary>
    /// <param name="targetSlotId">Identifier of the anchor slot.</param>
    /// <param name="order">Tie-breaker sort key among multiple items placed after the same anchor.</param>
    public static ChatSlotPlacement After(string targetSlotId, int order = 0) =>
        new(ChatSlotRelativePosition.After, targetSlotId, order);
}

/// <summary>
/// Describes a priority-ranked visual override replacing a built-in or contributed slot while preserving
/// underlying host bindings for reversible restoration on disposal.
/// </summary>
/// <param name="OverrideId">Unique identifier of this override registration.</param>
/// <param name="Replacement">Replacement contribution rendered while this override sits on top of the priority stack.</param>
/// <param name="Priority">Precedence rank; higher values win over lower-priority overrides.</param>
public sealed record ChatSlotOverride(
    string OverrideId,
    ChatContribution Replacement,
    int Priority = 0);

/// <summary>
/// Provides contextual details when attaching a live slot decorator via <see cref="ChatSlotDecorator"/>.
/// </summary>
/// <param name="TargetSlotId">The target slot identifier currently realized.</param>
/// <param name="Surface">The surface context where <paramref name="Control"/> is attached.</param>
/// <param name="Control">The realized host or mod control instance.</param>
public sealed record ChatSlotDecorationContext(
    string TargetSlotId,
    ChatSurfaceContext Surface,
    Control Control);

/// <summary>
/// Describes a reversible decorator attached to the realized control of a built-in or contributed slot.
/// </summary>
/// <param name="DecoratorId">Unique identifier of this decorator registration.</param>
/// <param name="Attach">Callback invoked for each realized control, returning a lease disposed before detach or unload.</param>
/// <param name="Priority">Deterministic attachment order rank (smaller priorities attach earlier).</param>
public sealed record ChatSlotDecorator(
    string DecoratorId,
    Func<ChatSlotDecorationContext, IDisposable> Attach,
    int Priority = 0);

/// <summary>
/// Describes a lazily instantiated navigation panel hosted inside <see cref="ChatSlotIds.LeftSidebarContent"/>
/// of <see cref="Everywhere.Views.ChatWindow"/>.
/// </summary>
/// <param name="Id">Unique panel identifier (conventionally <c>&lt;modId&gt;.panel.&lt;name&gt;</c>).</param>
/// <param name="TitleKey">Localized navigation tab title.</param>
/// <param name="IconKind">Icon shown on the panel's navigation tab button.</param>
/// <param name="ViewFactory">Lazy factory invoked only when the left drawer is opened and this panel is active.</param>
/// <param name="Order">Sort order among left sidebar navigation tabs.</param>
/// <param name="BadgeSelector">Optional lightweight badge text selector rendered on the tab header.</param>
public sealed record ChatLeftSidebarPanelDescriptor(
    string Id,
    IDynamicLocaleKey TitleKey,
    TablerIconKind IconKind,
    Func<ChatSurfaceContext, ChatSurfaceViewLease> ViewFactory,
    int Order = 0,
    Func<ChatSurfaceContext, string?>? BadgeSelector = null);
