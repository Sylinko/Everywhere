using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Tabler.Avalonia;

namespace Everywhere.Views;

/// <summary>
/// Lists the available tab factories without creating their tabs or retaining mod icons while hidden.
/// </summary>
internal sealed partial class ChatRightSidebarStartPage : UserControl
{
    public static IValueConverter CreateIcon { get; } =
        new FuncValueConverter<ChatRightSidebarTemplate, Control>(static template =>
            template?.CreateIcon?.Invoke() ?? new TablerIcon { Kind = TablerIconKind.AppWindow });

    public static IMultiValueConverter GetColumns { get; } =
        new FuncMultiValueConverter<object?, int>(static values =>
        {
            var inputs = values as IList<object?> ?? [.. values];
            if (inputs is not [double width, int count]) return 1;

            // Leave room for the label and never reserve empty columns for unavailable tools.
            var columns = width switch
            {
                >= 450 => 4,
                >= 360 => 3,
                >= 216 => 2,
                _ => 1
            };
            return Math.Clamp(count, 1, columns);
        });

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
