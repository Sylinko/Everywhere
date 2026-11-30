using Avalonia.Controls;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Chat.Plugins;
using Everywhere.Collections;

namespace Everywhere.Views;

/// <summary>
/// Displays the live log stream for an <see cref="McpChatPlugin"/> inside a modal dialog.
/// </summary>
public sealed partial class McpPluginLogsView : UserControl
{
    public static readonly StyledProperty<bool> ShowTimestampProperty =
        AvaloniaProperty.Register<McpPluginLogsView, bool>(nameof(ShowTimestamp));

    public IReadOnlyBindableList<McpChatPlugin.LogEntry> LogEntries { get; }

    public IRelayCommand CopyLogsCommand { get; }

    public bool ShowTimestamp
    {
        get => GetValue(ShowTimestampProperty);
        set => SetValue(ShowTimestampProperty, value);
    }

    public McpPluginLogsView(McpChatPlugin plugin, IRelayCommand copyLogsCommand)
    {
        LogEntries = plugin.LogEntries;
        CopyLogsCommand = copyLogsCommand;
        InitializeComponent();
    }
}
