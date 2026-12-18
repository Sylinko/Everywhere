using System.Windows.Input;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.I18N;
using Tabler.Avalonia;

namespace Everywhere.Mods.Api;

/// <summary>
/// Specifies the default TitleBar pinning preference for a contribution in <see cref="ChatSlotIds.TitleBarExtensions"/>
/// before a user has customized pin state.
/// </summary>
public enum ChatExtensionPinHint
{
    /// <summary>
    /// Keep inside the TitleBar <c>🧩</c> Extensions drawer by default until pinned by the user.
    /// </summary>
    Unpinned,

    /// <summary>
    /// Request placement directly on the TitleBar by default when space permits.
    /// </summary>
    Pinned
}

/// <summary>
/// Pairs a newly created per-surface <see cref="Control"/> with an optional <see cref="IDisposable"/> lease
/// that is disposed when that surface unmounts or swaps out.
/// </summary>
/// <param name="View">The realized control instance created for one surface.</param>
/// <param name="Lease">Optional lifetime lease disposed when the view is torn down.</param>
public readonly record struct ChatSurfaceViewLease(Control View, IDisposable? Lease = null);

/// <summary>
/// Base descriptor for observable UI contributions managed across one or more chat surfaces.
/// </summary>
public abstract class ChatContribution : ObservableObject
{
    /// <summary>
    /// Gets the globally unique identifier for this contribution (conventionally <c>&lt;modId&gt;.&lt;name&gt;</c>).
    /// </summary>
    public required string Id { get; init; }

    /// <summary>
    /// Gets the localized title key displayed in tooltips, overflow menus, and settings inspection UI.
    /// </summary>
    public required IDynamicLocaleKey TitleKey { get; init; }

    /// <summary>
    /// Gets the optional subset of surface kinds supported by this contribution.
    /// When <see langword="null"/>, all compatible surface kinds are supported.
    /// </summary>
    public IReadOnlySet<ChatSurfaceKind>? SupportedSurfaces { get; init; }

    /// <summary>
    /// Determines whether this contribution may be materialized on <paramref name="kind"/>.
    /// </summary>
    /// <param name="kind">The target surface kind.</param>
    /// <returns><see langword="true"/> when supported; otherwise <see langword="false"/>.</returns>
    public bool SupportsSurface(ChatSurfaceKind kind) =>
        SupportedSurfaces is null || SupportedSurfaces.Contains(kind);
}

/// <summary>
/// Describes a reusable button, toggle, or flyout-bearing action realized cleanly across TitleBar,
/// Extensions drawer, Composer, Transcript footer, or Capsule surfaces.
/// </summary>
public partial class ChatActionContribution : ChatContribution
{
    /// <summary>
    /// Gets or sets the optional localized tooltip key shown on hover.
    /// </summary>
    [ObservableProperty]
    public partial IDynamicLocaleKey? TooltipKey { get; set; }

    /// <summary>
    /// Gets or sets the vector icon kind rendered when <see cref="IconFactory"/> is not supplied.
    /// </summary>
    [ObservableProperty]
    public partial TablerIconKind? IconKind { get; set; }

    /// <summary>
    /// Gets the optional per-surface icon factory for custom vector or glyph icons.
    /// </summary>
    public Func<ChatSurfaceContext, Control?>? IconFactory { get; init; }

    /// <summary>
    /// Gets or sets optional short badge text (such as a compact count) shown on overflow rows or buttons.
    /// </summary>
    [ObservableProperty]
    public partial string? BadgeText { get; set; }

    /// <summary>
    /// Gets or sets whether this action renders and behaves as a two-state <see cref="Avalonia.Controls.Primitives.ToggleButton"/>.
    /// </summary>
    [ObservableProperty]
    public partial bool IsToggle { get; set; }

    /// <summary>
    /// Gets or sets the checked state when <see cref="IsToggle"/> is <see langword="true"/>.
    /// </summary>
    [ObservableProperty]
    public partial bool IsChecked { get; set; }

    /// <summary>
    /// Gets or sets whether the action control is enabled.
    /// </summary>
    [ObservableProperty]
    public partial bool IsEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets whether the action control is visible.
    /// </summary>
    [ObservableProperty]
    public partial bool IsVisible { get; set; } = true;

    /// <summary>
    /// Gets or sets the command executed when the action is invoked.
    /// </summary>
    [ObservableProperty]
    public partial ICommand? Command { get; set; }

    /// <summary>
    /// Gets or sets the parameter passed to <see cref="Command"/>.
    /// </summary>
    [ObservableProperty]
    public partial object? CommandParameter { get; set; }

    /// <summary>
    /// Gets an optional factory returning popover content attached to the realized button.
    /// </summary>
    public Func<ChatSurfaceContext, Control>? FlyoutContentFactory { get; init; }

    /// <summary>
    /// Gets an optional callback invoked per realized control to attach extra input interactions
    /// (for example pointer-wheel gestures), returning a lease disposed when the surface tears down.
    /// </summary>
    public Func<ChatSurfaceContext, Control, IDisposable>? AttachInteraction { get; init; }

    /// <summary>
    /// Gets the default pinning preference when placed in <see cref="ChatSlotIds.TitleBarExtensions"/>.
    /// </summary>
    public ChatExtensionPinHint DefaultPinHint { get; init; } = ChatExtensionPinHint.Unpinned;
}

/// <summary>
/// Describes a bespoke per-surface custom control contribution (for example multi-slice gauges or live pills)
/// realized independently for each active surface via <see cref="ViewFactory"/>.
/// </summary>
public sealed partial class ChatViewContribution : ChatContribution
{
    /// <summary>
    /// Gets the factory creating a fresh visual control and optional lease for one surface instance.
    /// </summary>
    public required Func<ChatSurfaceContext, ChatSurfaceViewLease> ViewFactory { get; init; }

    /// <summary>
    /// Gets or sets whether the contributed view container is visible.
    /// </summary>
    [ObservableProperty]
    public partial bool IsVisible { get; set; } = true;

    /// <summary>
    /// Gets the default pinning preference when placed in <see cref="ChatSlotIds.TitleBarExtensions"/>.
    /// </summary>
    public ChatExtensionPinHint DefaultPinHint { get; init; } = ChatExtensionPinHint.Unpinned;
}

/// <summary>
/// Describes a menu item contributed to a built-in menu slot such as
/// <see cref="ChatSlotIds.ComposerAttachmentsMenu"/>.
/// </summary>
public partial class ChatMenuItemContribution : ChatContribution
{
    /// <summary>
    /// Gets or sets the optional Tabler icon kind displayed beside the menu header.
    /// </summary>
    [ObservableProperty]
    public partial TablerIconKind? IconKind { get; set; }

    /// <summary>
    /// Gets an optional per-surface icon factory used instead of <see cref="IconKind"/> when provided.
    /// </summary>
    public Func<ChatSurfaceContext, Control?>? IconFactory { get; init; }

    /// <summary>
    /// Gets or sets the command invoked when the menu item is clicked.
    /// </summary>
    [ObservableProperty]
    public partial ICommand? Command { get; set; }

    /// <summary>
    /// Gets or sets the optional parameter passed to <see cref="Command"/>.
    /// </summary>
    [ObservableProperty]
    public partial object? CommandParameter { get; set; }

    /// <summary>
    /// Gets or sets the optional shortcut hint text displayed alongside the menu item.
    /// </summary>
    [ObservableProperty]
    public partial string? GestureHint { get; set; }

    /// <summary>
    /// Gets or sets whether the menu item is enabled.
    /// </summary>
    [ObservableProperty]
    public partial bool IsEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets whether the menu item is visible.
    /// </summary>
    [ObservableProperty]
    public partial bool IsVisible { get; set; } = true;
}

/// <summary>
/// Describes a custom section contributed to a built-in flyout such as
/// <see cref="ChatSlotIds.ComposerContextUsageFlyout"/>.
/// </summary>
public sealed partial class ChatFlyoutSectionContribution : ChatContribution
{
    /// <summary>
    /// Gets the factory creating the section control and optional disposal lease each time the flyout builds.
    /// </summary>
    public required Func<ChatSurfaceContext, ChatSurfaceViewLease> SectionFactory { get; init; }

    /// <summary>
    /// Gets or sets whether the flyout section is visible.
    /// </summary>
    [ObservableProperty]
    public partial bool IsVisible { get; set; } = true;
}
