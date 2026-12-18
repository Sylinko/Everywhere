using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Configuration;
using Everywhere.I18N;
using System.Text.Json.Serialization;

namespace Everywhere.Mods.Api;

/// <summary>
/// Persists user preferences for <c>everywhere.api</c> and builds inspection controls
/// surfaced on the Everywhere Mod Details settings page.
/// </summary>
[GeneratedSettingsItems]
public sealed partial class ApiSettings : ObservableObject
{
    internal Func<IReadOnlyList<ExtensionSettingsSnapshot>>? ExtensionSnapshotProvider { get; set; }

    internal Action<string, bool>? SetExtensionPinnedHandler { get; set; }

    internal Action? ResetPinsHandler { get; set; }

    internal Func<IReadOnlyList<SlotRuleSnapshot>>? SlotRuleSnapshotProvider { get; set; }

    /// <summary>
    /// Gets or sets whether right sidebar tabs marked with
    /// <see cref="ChatRightSidebarTabDescriptor.ShouldAutoOpenInExpanded"/> automatically open when
    /// <see cref="Everywhere.Views.ChatWindow"/> widens into expanded mode.
    /// </summary>
    [ObservableProperty]
    [DynamicLocaleKey(
        LocaleKey.Api_Settings_ShouldAutoOpenRightSidebar_Header,
        LocaleKey.Api_Settings_ShouldAutoOpenRightSidebar_Description)]
    [SettingsItem(Group = "_")]
    public partial bool ShouldAutoOpenRightSidebarInExpanded { get; set; } = true;

    /// <summary>
    /// Gets or sets explicit per-extension TitleBar pin overrides keyed by <see cref="ChatContribution.Id"/>.
    /// </summary>
    [ObservableProperty]
    [SettingsItemIgnore]
    public partial Dictionary<string, bool> ExtensionPinOverrides { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets or sets explicit ordering of pinned TitleBar extensions.
    /// </summary>
    [ObservableProperty]
    [SettingsItemIgnore]
    public partial List<string> PinnedExtensionOrder { get; set; } = [];

    /// <summary>
    /// Builds an interactive list allowing the user to pin, unpin, or reset TitleBar extensions.
    /// </summary>
    [JsonIgnore]
    [DynamicLocaleKey(
        LocaleKey.Api_Settings_PinnedExtensions_Header,
        LocaleKey.Api_Settings_PinnedExtensions_Description)]
    [SettingsItem(Group = "_")]
    public SettingsControl<StackPanel> PinnedExtensionsControl => new(
        CreatePinnedExtensionsPanel,
        isCacheEnabled: false);

    /// <summary>
    /// Builds a read-only summary showing active <c>OverrideSlot</c> and <c>DecorateSlot</c> rules.
    /// </summary>
    [JsonIgnore]
    [DynamicLocaleKey(
        LocaleKey.Api_Settings_SlotOverrides_Header,
        LocaleKey.Api_Settings_SlotOverrides_Description)]
    [SettingsItem(Group = "_")]
    public SettingsControl<StackPanel> SlotOverridesControl => new(
        CreateSlotOverridesPanel,
        isCacheEnabled: false);

    /// <summary>
    /// Initializes settings with defaults; used by source-generated settings deserialization.
    /// </summary>
    public ApiSettings() { }

    private StackPanel CreatePinnedExtensionsPanel()
    {
        var root = new StackPanel
        {
            Spacing = 8
        };

        var items = ExtensionSnapshotProvider?.Invoke() ?? [];
        if (items.Count == 0)
        {
            var emptyText = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap
            };
            emptyText.Classes.Add("Muted");
            emptyText.Classes.Add("Caption");
            emptyText.Text = LocaleKey.Api_Settings_PinnedExtensions_Empty.I18N();
            root.Children.Add(emptyText);
            return root;
        }

        foreach (var item in items)
        {
            var row = new DockPanel
            {
                LastChildFill = true
            };

            var pinButton = new Avalonia.Controls.Primitives.ToggleButton
            {
                Content = LocaleKey.Api_ExtensionsDrawer_Pin_ToolTip.I18N(),
                IsChecked = item.IsPinned,
                VerticalAlignment = VerticalAlignment.Center
            };
            pinButton.Classes.Add("Outline");
            pinButton.Classes.Add("Compact");
            DockPanel.SetDock(pinButton, Dock.Right);
            pinButton.IsCheckedChanged += (_, _) =>
            {
                SetExtensionPinnedHandler?.Invoke(item.Id, pinButton.IsChecked is true);
            };
            row.Children.Add(pinButton);

            var titleStack = new StackPanel
            {
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center
            };
            titleStack.Children.Add(new TextBlock
            {
                Text = item.TitleKey.ToString() ?? item.Id,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            var idBlock = new TextBlock
            {
                Text = item.Id,
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            idBlock.Classes.Add("Muted");
            idBlock.Classes.Add("Caption");
            titleStack.Children.Add(idBlock);
            row.Children.Add(titleStack);

            root.Children.Add(row);
        }

        var resetButton = new Button
        {
            Content = LocaleKey.Api_Settings_PinnedExtensions_ResetButton.I18N(),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        resetButton.Classes.Add("Outline");
        resetButton.Classes.Add("Compact");
        resetButton.Click += (_, _) => ResetPinsHandler?.Invoke();
        root.Children.Add(resetButton);

        return root;
    }

    private StackPanel CreateSlotOverridesPanel()
    {
        var root = new StackPanel
        {
            Spacing = 6
        };

        var rules = SlotRuleSnapshotProvider?.Invoke() ?? [];
        if (rules.Count == 0)
        {
            var emptyText = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap
            };
            emptyText.Classes.Add("Muted");
            emptyText.Classes.Add("Caption");
            emptyText.Text = LocaleKey.Api_Settings_SlotOverrides_Empty.I18N();
            root.Children.Add(emptyText);
            return root;
        }

        foreach (var rule in rules)
        {
            var kindText = rule.IsOverride
                ? LocaleKey.Api_Settings_SlotOverrides_KindOverride.I18N()
                : LocaleKey.Api_Settings_SlotOverrides_KindDecorator.I18N();
            var line = new TextBlock
            {
                Text = $"[{kindText}] {rule.TargetSlotId} <- {rule.RuleId} (priority {rule.Priority})",
                TextWrapping = TextWrapping.Wrap
            };
            line.Classes.Add("Caption");
            root.Children.Add(line);
        }

        return root;
    }
}

internal readonly record struct ExtensionSettingsSnapshot(
    string Id,
    IDynamicLocaleKey TitleKey,
    bool IsPinned);

internal readonly record struct SlotRuleSnapshot(
    string TargetSlotId,
    string RuleId,
    int Priority,
    bool IsOverride);

/// <summary>
/// Provides explicit settings metadata owned by <c>everywhere.api</c>.
/// </summary>
[GeneratedSettingsDescriptor(typeof(ApiSettings))]
public partial class ApiSettingsDescriptors;

/// <summary>
/// Keeps JSON serializer metadata for <see cref="ApiSettings"/> isolated inside <c>everywhere.api</c>.
/// </summary>
[JsonSerializable(typeof(ApiSettings))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(Dictionary<string, bool>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(string))]
internal partial class ApiSettingsJsonSerializerContext : JsonSerializerContext;
