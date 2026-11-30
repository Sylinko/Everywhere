using Avalonia.Controls;

namespace Everywhere.Views;

/// <summary>
/// Modal detail view displaying a built-in plugin's full description, configuration items,
/// warnings, and included tools.
/// </summary>
public sealed partial class ChatPluginDetailView : UserControl
{
    public ChatPluginDetailView(ToolPluginPresentation pluginPresentation)
    {
        DataContext = pluginPresentation;
        InitializeComponent();
    }
}
