using Avalonia.Controls;
using Avalonia.LogicalTree;
using Everywhere.Chat.Plugins;
using Everywhere.Interactions;

namespace Everywhere.Views;

/// <summary>
/// Hosts a fresh plugin-provided quick-settings control inside a clickable capability card while
/// isolating pointer and click events so inner controls do not trigger the enclosing card action.
/// </summary>
public sealed class ChatPluginQuickSettingsHost : ContentControl
{
    public static readonly StyledProperty<ChatPlugin?> PluginProperty =
        AvaloniaProperty.Register<ChatPluginQuickSettingsHost, ChatPlugin?>(nameof(Plugin));

    public ChatPlugin? Plugin
    {
        get => GetValue(PluginProperty);
        set => SetValue(PluginProperty, value);
    }

    static ChatPluginQuickSettingsHost()
    {
        PluginProperty.Changed.AddClassHandler<ChatPluginQuickSettingsHost>(static (sender, _) => sender.RebuildContent());
    }

    public ChatPluginQuickSettingsHost()
    {
        StopInteractionBubblingBehavior.Attach(this, stopOnSelf: false);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RebuildContent();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Content = null;
    }

    private void RebuildContent()
    {
        Content = ((ILogical)this).IsAttachedToLogicalTree || VisualRoot is not null
            ? Plugin?.CreateQuickSettingsControl()
            : null;
    }
}
