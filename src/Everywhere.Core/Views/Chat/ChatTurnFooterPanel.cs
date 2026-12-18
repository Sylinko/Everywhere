using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Everywhere.Views;

/// <summary>
/// Represents the realized footer container of a single assistant turn row inside
/// <see cref="ChatMessageItemsControl"/> and reports attach/detach lifecycle events for UI extensibility.
/// </summary>
public sealed class ChatTurnFooterPanel : StackPanel
{
    private ChatMessageItemsControl? _owner;

    /// <summary>
    /// Finds a named child control inside this footer panel.
    /// </summary>
    /// <param name="name">The template or XAML element name to locate.</param>
    /// <returns>The matching control if found; otherwise <see langword="null"/>.</returns>
    public Control? FindSlotControl(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return this.FindControl<Control>(name) ??
            this.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal));
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        var owner = this.FindAncestorOfType<ChatMessageItemsControl>();
        if (ReferenceEquals(_owner, owner))
        {
            return;
        }

        _owner?.NotifyTurnFooterDetached(this);
        _owner = owner;
        _owner?.NotifyTurnFooterAttached(this);
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _owner?.NotifyTurnFooterDetached(this);
        _owner = null;

        base.OnDetachedFromVisualTree(e);
    }
}
