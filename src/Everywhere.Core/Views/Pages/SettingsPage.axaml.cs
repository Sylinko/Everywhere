using System.Collections.ObjectModel;
using Avalonia.Controls;
using Everywhere.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Tabler.Avalonia;

namespace Everywhere.Views.Pages;

/// <summary>
/// A hub control representing a settings category page, which displays a list of items that can be navigated to.
/// </summary>
public sealed partial class SettingsPage : UserControl, IMainViewNavigationTopLevelItemWithSubItems
{
    public int Index => 100;

    public TablerIconKind Icon => TablerIconKind.Settings;

    public IDynamicLocaleKey TitleKey { get; } = new DynamicLocaleKey(LocaleKey.SettingsPage_Title);

    /// <summary>
    /// Gets the settings category entries displayed on this page.
    /// IMPORTANT: Never replace <see cref="Item"/> with raw <see cref="SettingsCategoryPage"/> or
    /// <see cref="IMainViewNavigationSubItem"/> controls in <see cref="ItemsControl.ItemsSource"/>.
    /// Avalonia's <c>ItemsPresenter</c> checks <c>item is Control</c> and directly inserts <c>Control</c>
    /// instances into the visual tree while ignoring <c>ItemTemplate</c>, causing a runtime crash when
    /// navigated to or laid out repeatedly.
    /// </summary>
    public ObservableCollection<Item> Items { get; }

    public SettingsPage(IServiceProvider serviceProvider)
    {
        var settings = serviceProvider.GetRequiredService<Settings>();
        Items =
        [
            MakeItem(settings.Common),
            MakeItem(settings.Display),
            MakeItem(settings.Shortcut),
            MakeItem(settings.ChatWindow),
            MakeItem(settings.SystemAssistant),
            MakeItem(settings.TextSelection),
        ];

        InitializeComponent();

        static Item MakeItem(ISettingsCategory category) => new(category, new SettingsCategoryPage(category));
    }

    public IEnumerable<IMainViewNavigationSubItem> CreateSubItems() => Items.Select(i => i.Page);

    internal void InsertItem(Item item)
    {
        var index = Items
            .AsValueEnumerable()
            .TakeWhile(existing => existing.Category.Index <= item.Category.Index)
            .Count();
        Items.Insert(index, item);
    }

    internal bool RemoveItem(Item item) => Items.Remove(item);

    /// <summary>
    /// Non-Control view-model wrapper pairing a settings category with its sub-page.
    /// DO NOT remove this wrapper: Avalonia <c>ItemsPresenter</c> attaches raw <c>Control</c> items
    /// directly onto the visual tree instead of applying <c>ItemTemplate</c>, which crashes at runtime.
    /// </summary>
    public sealed record Item(ISettingsCategory Category, SettingsCategoryPage Page);
}
