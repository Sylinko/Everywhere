using Avalonia.Controls;
using Everywhere.Configuration;

namespace Everywhere.Views;

public sealed class SettingsControlPresenter : Decorator
{
    public static readonly StyledProperty<SettingsControlItem?> ItemProperty =
        AvaloniaProperty.Register<SettingsControlPresenter, SettingsControlItem?>(nameof(Item));

    public SettingsControlItem? Item
    {
        get => GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    private ISettingsItemAware? _attachedAware;
    private bool _isAttached;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ItemProperty)
        {
            ApplyItem();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _isAttached = true;
        ApplyItem();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        _attachedAware?.AttachSettingsItem(null);
        _attachedAware = null;
        Child = null;

        base.OnDetachedFromVisualTree(e);
    }

    private void ApplyItem()
    {
        var nextItem = _isAttached ? Item : null;
        if (nextItem is null)
        {
            _attachedAware?.AttachSettingsItem(null);
            _attachedAware = null;
            Child = null;
            return;
        }

        var nextControl = nextItem.CreateControl();
        var nextAware = nextControl as ISettingsItemAware;
        if (!ReferenceEquals(_attachedAware, nextAware))
        {
            _attachedAware?.AttachSettingsItem(null);
            _attachedAware = nextAware;
        }

        _attachedAware?.AttachSettingsItem(nextItem);
        Child = nextControl;
    }
}
