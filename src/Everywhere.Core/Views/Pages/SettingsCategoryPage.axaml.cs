using Avalonia.Controls;
using Avalonia.Threading;
using Everywhere.Configuration;
using Tabler.Avalonia;

namespace Everywhere.Views.Pages;

/// <summary>
/// Represents a settings category page that displays a list of settings items.
/// It dynamically creates settings items based on the properties of a specified settings category.
/// </summary>
public sealed partial class SettingsCategoryPage : UserControl, IMainViewNavigationSubItem
{
    public int Index { get; }

    public string RouteKey { get; }

    public TablerIconKind Icon { get; }

    public IDynamicLocaleKey TitleKey => _settingsCategory?.TitleKey ?? DirectLocaleKey.Empty;

    public SettingsItems? SettingItems => _settingsCategory?.SettingsItems;

    public Type GroupType { get; }

    public IDynamicLocaleKey? DescriptionKey => _settingsCategory?.DescriptionKey;

    private ISettingsCategory? _settingsCategory;

    public SettingsCategoryPage(ISettingsCategory settingsCategory)
    {
        _settingsCategory = settingsCategory;
        Index = settingsCategory.Index;
        RouteKey = settingsCategory.RouteKey;
        Icon = settingsCategory.Icon;
        GroupType = settingsCategory.GroupType;
        InitializeComponent();
    }

    public void Detach()
    {
        Dispatcher.UIThread.VerifyAccess();
        _settingsCategory = null;
        SettingsItemsControl.ItemsSource = null;
        SettingsItemsControl.DataContext = null;
        DataContext = null;
    }
}