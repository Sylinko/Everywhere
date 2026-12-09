using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Threading;
using Everywhere.AI;

namespace Everywhere.Views;

/// <summary>
/// Applies a built-in provider's defaults only for an explicit selection in the editor.
/// Restoring a saved configuration or attaching the control only updates its displayed selection.
/// </summary>
public sealed partial class PresetModelProviderSelector : ComboBox
{
    public PresetAssistantConfiguration Configuration { get; }

    protected override Type StyleKeyOverride => typeof(ComboBox);

    private readonly AssistantCatalog _catalog;
    private bool _isAttached;
    private bool _isSynchronizing;

    public PresetModelProviderSelector(
        PresetAssistantConfiguration configuration,
        AssistantCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(catalog);

        Configuration = configuration;
        _catalog = catalog;

        InitializeComponent();
        ItemsSource = PresetModelTemplates.Providers;
        TextSearch.SetTextBinding(this, CompiledBinding.Create(static (ModelProviderTemplate template) => template.Id));
        SelectionChanged += HandleSelectionChanged;
        SynchronizeSelectedItem();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;

        Configuration.PropertyChanged += HandleConfigurationChanged;
        SynchronizeSelectedItem();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        Configuration.PropertyChanged -= HandleConfigurationChanged;

        base.OnDetachedFromVisualTree(e);
    }

    private void HandleSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isAttached ||
            _isSynchronizing ||
            SelectedItem is not ModelProviderTemplate selected ||
            string.Equals(selected.Id, Configuration.ProviderId, StringComparison.Ordinal))
        {
            return;
        }

        _catalog.ApplyPresetProvider(Configuration, selected);
    }

    private void HandleConfigurationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PresetAssistantConfiguration.ProviderId))
        {
            Dispatcher.UIThread.PostOnDemand(SynchronizeSelectedItem);
        }
    }

    private void SynchronizeSelectedItem()
    {
        _isSynchronizing = true;
        try
        {
            SelectedItem = Configuration.ModelProviderTemplate;
        }
        finally
        {
            _isSynchronizing = false;
        }
    }
}
