using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;

namespace Everywhere.Views;

/// <summary>
/// Lists the available tab factories without creating their tabs or retaining mod icons while hidden.
/// </summary>
internal sealed partial class ChatRightSidebarStartPage : UserControl
{
    public static IValueConverter CreateIcon { get; } =
        new FuncValueConverter<ChatRightSidebarTemplate, Control?>(template => template?.CreateIcon?.Invoke());

    public ChatRightSidebarStartPage()
    {
        InitializeComponent();
    }

    private void HandleOpen(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ChatRightSidebar sidebar && sender is Button { DataContext: ChatRightSidebarTemplate template })
        {
            sidebar.OpenTabFromTemplate(template.Id);
        }
    }
}
