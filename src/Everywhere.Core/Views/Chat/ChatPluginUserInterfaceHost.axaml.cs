using System.Collections.Specialized;
using Avalonia.Controls;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;

namespace Everywhere.Views;

public sealed class ChatPluginUserInterfaceHost : ContentControl
{
    public static readonly StyledProperty<IList<ChatPluginUserInterfaceItem>?> ItemsSourceProperty =
        AvaloniaProperty.Register<ChatPluginUserInterfaceHost, IList<ChatPluginUserInterfaceItem>?>(nameof(ItemsSource));

    /// <summary>
    /// Defines the <see cref="SendKeyMode"/> property forwarded to interactive plugin cards.
    /// </summary>
    public static readonly StyledProperty<ChatSendKeyMode> SendKeyModeProperty =
        AvaloniaProperty.Register<ChatPluginUserInterfaceHost, ChatSendKeyMode>(nameof(SendKeyMode));

    public IList<ChatPluginUserInterfaceItem>? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    /// <summary>
    /// Gets or sets the configured chat send-key mode forwarded to hosted interactive cards.
    /// </summary>
    public ChatSendKeyMode SendKeyMode
    {
        get => GetValue(SendKeyModeProperty);
        set => SetValue(SendKeyModeProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ItemsSourceProperty)
        {
            if (change.OldValue is INotifyCollectionChanged oldCollection)
            {
                oldCollection.CollectionChanged -= HandleItemsSourceChanged;
            }

            if (change.NewValue is INotifyCollectionChanged newCollection)
            {
                newCollection.CollectionChanged += HandleItemsSourceChanged;
            }

            HandleItemsSourceChanged();
        }
    }

    private void HandleItemsSourceChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        HandleItemsSourceChanged();
    }

    private void HandleItemsSourceChanged()
    {
        Content = ItemsSource?.FirstOrDefault();
    }
}