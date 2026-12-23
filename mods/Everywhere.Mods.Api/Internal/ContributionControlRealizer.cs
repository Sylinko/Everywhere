using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Everywhere.Interactions;
using Everywhere.Utilities;
using Tabler.Avalonia;

namespace Everywhere.Mods.Api.Internal;

/// <summary>
/// Realizes <see cref="ChatContribution"/> and <see cref="ChatMenuItemContribution"/> descriptors into
/// standard Avalonia controls with deterministic disposal of property subscriptions, tooltips, flyouts,
/// and per-surface view/interaction leases.
/// </summary>
internal static class ContributionControlRealizer
{
    internal static ConstantObservable<bool> FalseObservable { get; } = new(false);

    internal static RealizedNodeLease RealizeZoneContribution(
        ChatContribution contribution,
        ChatSurfaceContext surface,
        string zoneId,
        bool isTitleBarButton)
    {
        return contribution switch
        {
            ChatActionContribution action => RealizeAction(action, surface, zoneId, isTitleBarButton),
            ChatViewContribution view => RealizeView(view, surface, zoneId),
            _ => throw new NotSupportedException($"Unsupported contribution type '{contribution.GetType().FullName}'.")
        };
    }

    internal static RealizedMenuItemLease RealizeMenuItem(
        ChatMenuItemContribution contribution,
        ChatSurfaceContext surface,
        Action? onInvoked = null)
    {
        var disposables = new ApiCompositeDisposable();
        var menuItem = new MenuItem
        {
            Name = contribution.Id
        };

        void SyncProperties()
        {
            menuItem.IsEnabled = contribution.IsEnabled;
            menuItem.IsVisible = contribution.IsVisible;
            menuItem.Command = contribution.Command;
            menuItem.CommandParameter = contribution.CommandParameter;

            if (TryParseKeyGesture(contribution.GestureHint, out var gesture))
            {
                menuItem.InputGesture = gesture;
            }
            else
            {
                menuItem.InputGesture = null;
            }

            if (contribution.IconFactory is not null)
            {
                menuItem.Icon = contribution.IconFactory(surface);
            }
            else if (contribution.IconKind is { } iconKind)
            {
                menuItem.Icon = new TablerIcon
                {
                    Kind = iconKind,
                    Size = 16
                };
            }
            else
            {
                menuItem.Icon = null;
            }
        }

        disposables.Add(menuItem.Bind(HeaderedSelectingItemsControl.HeaderProperty, contribution.TitleKey));
        // HeaderProperty is defined on HeaderedSelectingItemsControl? Wait — MenuItem derives from HeaderedSelectingItemsControl! Let's verify.
        // Using MenuItem.HeaderProperty resolves HeaderedSelectingItemsControl.HeaderProperty directly.
        SyncProperties();

        PropertyChangedEventHandler handler = (_, _) => SyncProperties();
        contribution.PropertyChanged += handler;
        disposables.Add(Disposable.Create(() => contribution.PropertyChanged -= handler));

        if (onInvoked is not null)
        {
            EventHandler<RoutedEventArgs> clickHandler = (_, _) => onInvoked();
            menuItem.Click += clickHandler;
            disposables.Add(Disposable.Create(() => menuItem.Click -= clickHandler));
        }

        return new RealizedMenuItemLease(menuItem, disposables);
    }

    private static RealizedNodeLease RealizeAction(
        ChatActionContribution action,
        ChatSurfaceContext surface,
        string zoneId,
        bool isTitleBarButton)
    {
        var disposables = new ApiCompositeDisposable();
        var button = action.IsToggle ? new ToggleButton() : new Button();
        button.Focusable = false;
        button.VerticalAlignment = VerticalAlignment.Center;

        var isSidebarAction = zoneId is ChatSlotIds.LeftSidebarHeader or ChatSlotIds.LeftSidebarFooter or ChatSlotIds.RightSidebarFooter;

        if (isTitleBarButton)
        {
            button.Classes.Add("TitleBar");
            WindowDecorationProperties.SetElementRole(button, WindowDecorationsElementRole.User);
        }
        else if (isSidebarAction)
        {
            button.Classes.Add("Ghost");
            button.Height = 32;
            button.Padding = new Thickness(10, 0);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            if (Application.Current?.TryGetResource(
                    "XlCornerRadius",
                    Application.Current.ActualThemeVariant,
                    out var cornerRadiusObj) is true &&
                cornerRadiusObj is CornerRadius cornerRadius)
            {
                button.CornerRadius = cornerRadius;
            }

            if (!action.IsToggle && action.FlyoutContentFactory is null)
            {
                AutoCloseOverlayDrawerBehavior.SetClosesDrawerOnClick(button, true);
            }
        }
        else if (zoneId == ChatSlotIds.ComposerLeading || zoneId == ChatSlotIds.ComposerTrailing)
        {
            button.Classes.Add("Ghost");
            button.Classes.Add("Rounded");
            if (zoneId == ChatSlotIds.ComposerLeading)
            {
                DockPanel.SetDock(button, Dock.Left);
            }
            else
            {
                button.Margin = new Thickness(0, 0, 4, 0);
            }
        }
        else if (zoneId == ChatSlotIds.TranscriptMessageFooter)
        {
            button.Classes.Add("Ghost");
            button.Classes.Add("Minimal");
        }
        else
        {
            button.Classes.Add("Ghost");
            button.Classes.Add("Compact");
        }

        var iconContainer = new ContentControl
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        var badgeBorder = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = isSidebarAction ? VerticalAlignment.Center : VerticalAlignment.Top,
            Padding = new Thickness(3, 0),
            CornerRadius = new CornerRadius(6),
            IsHitTestVisible = false
        };
        var badgeTextBlock = new TextBlock
        {
            FontSize = 9,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        badgeBorder.Child = badgeTextBlock;
        if (isSidebarAction)
        {
            var titleTextBlock = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            disposables.Add(titleTextBlock.Bind(TextBlock.TextProperty, action.TitleKey));

            var rowGrid = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Auto)
                },
                ColumnSpacing = 8
            };
            iconContainer.SetValue(Grid.ColumnProperty, 0);
            titleTextBlock.SetValue(Grid.ColumnProperty, 1);
            badgeBorder.SetValue(Grid.ColumnProperty, 2);

            rowGrid.Children.Add(iconContainer);
            rowGrid.Children.Add(titleTextBlock);
            rowGrid.Children.Add(badgeBorder);
            button.Content = rowGrid;
        }
        else
        {
            var contentHost = new Panel();
            contentHost.Children.Add(iconContainer);
            contentHost.Children.Add(badgeBorder);
            button.Content = contentHost;
        }

        IDisposable? tooltipSubscription = null;
        var isSyncingChecked = false;

        void SyncTooltip()
        {
            DisposeHelper.DisposeToDefault(ref tooltipSubscription);
            var key = action.TooltipKey ?? action.TitleKey;
            tooltipSubscription = button.Bind(ToolTip.TipProperty, key);
        }

        void SyncAll()
        {
            button.IsEnabled = action.IsEnabled;
            button.IsVisible = action.IsVisible;
            button.Command = action.Command;
            button.CommandParameter = action.CommandParameter;

            if (button is ToggleButton toggle)
            {
                isSyncingChecked = true;
                try
                {
                    toggle.IsChecked = action.IsChecked;
                }
                finally
                {
                    isSyncingChecked = false;
                }
            }

            if (action.IconFactory is not null)
            {
                iconContainer.Content = action.IconFactory(surface);
                iconContainer.IsVisible = true;
            }
            else if (action.IconKind is { } iconKind)
            {
                const double iconSize = 16d;
                iconContainer.Content = new TablerIcon
                {
                    Kind = iconKind,
                    Size = iconSize,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                iconContainer.IsVisible = true;
            }
            else if (!isSidebarAction)
            {
                var fallback = new TextBlock
                {
                    VerticalAlignment = VerticalAlignment.Center
                };
                disposables.Add(fallback.Bind(TextBlock.TextProperty, action.TitleKey));
                iconContainer.Content = fallback;
                iconContainer.IsVisible = true;
            }
            else
            {
                iconContainer.Content = null;
                iconContainer.IsVisible = false;
            }

            var hasBadge = !string.IsNullOrWhiteSpace(action.BadgeText);
            badgeBorder.IsVisible = hasBadge;
            badgeTextBlock.Text = action.BadgeText;
            SyncTooltip();
        }

        SyncAll();

        PropertyChangedEventHandler propertyChanged = (_, args) =>
        {
            if (args.PropertyName == nameof(ChatActionContribution.IsToggle))
            {
                return;
            }

            SyncAll();
        };
        action.PropertyChanged += propertyChanged;
        disposables.Add(Disposable.Create(() =>
        {
            action.PropertyChanged -= propertyChanged;
            DisposeHelper.DisposeToDefault(ref tooltipSubscription);
        }));

        if (button is ToggleButton toggleButton)
        {
            EventHandler<RoutedEventArgs> checkedHandler = (_, _) =>
            {
                if (!isSyncingChecked)
                {
                    action.IsChecked = toggleButton.IsChecked is true;
                }
            };
            toggleButton.IsCheckedChanged += checkedHandler;
            disposables.Add(Disposable.Create(() => toggleButton.IsCheckedChanged -= checkedHandler));
        }

        if (action.FlyoutContentFactory is { } flyoutFactory)
        {
            var flyout = new Flyout
            {
                Placement = isTitleBarButton ? PlacementMode.BottomEdgeAlignedRight : PlacementMode.Top
            };
            EventHandler openedHandler = (_, _) => flyout.Content = flyoutFactory(surface);
            EventHandler closedHandler = (_, _) => flyout.Content = null;
            flyout.Opened += openedHandler;
            flyout.Closed += closedHandler;
            FlyoutBase.SetAttachedFlyout(button, flyout);
            EventHandler<RoutedEventArgs> clickHandler = (_, _) => FlyoutBase.ShowAttachedFlyout(button);
            button.Click += clickHandler;
            disposables.Add(Disposable.Create(() =>
            {
                button.Click -= clickHandler;
                flyout.Opened -= openedHandler;
                flyout.Closed -= closedHandler;
                flyout.Hide();
                flyout.Content = null;
                FlyoutBase.SetAttachedFlyout(button, null);
            }));
        }

        if (action.AttachInteraction is { } attachInteraction)
        {
            disposables.Add(attachInteraction(surface, button));
        }

        return new RealizedNodeLease(button, button, disposables);
    }

    private static RealizedNodeLease RealizeView(ChatViewContribution view, ChatSurfaceContext surface, string zoneId)
    {
        var disposables = new ApiCompositeDisposable();
        var viewLease = view.ViewFactory(surface);
        if (viewLease.Lease is { } lease)
        {
            disposables.Add(lease);
        }

        var isStageOrAbove = zoneId is ChatSlotIds.ComposerAbove or ChatSlotIds.StageOverlay or ChatSlotIds.EmptyStateFooter;
        var container = new Border
        {
            Child = viewLease.View,
            IsVisible = view.IsVisible,
            HorizontalAlignment = isStageOrAbove ? viewLease.View.HorizontalAlignment : HorizontalAlignment.Stretch,
            VerticalAlignment = isStageOrAbove ? viewLease.View.VerticalAlignment : VerticalAlignment.Center
        };

        if (surface.Kind == ChatSurfaceKind.PrimaryWindow)
        {
            WindowDecorationProperties.SetElementRole(container, WindowDecorationsElementRole.User);
        }

        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName == nameof(ChatViewContribution.IsVisible))
            {
                container.IsVisible = view.IsVisible;
            }
        };
        view.PropertyChanged += handler;
        disposables.Add(Disposable.Create(() =>
        {
            view.PropertyChanged -= handler;
            container.Child = null;
        }));

        return new RealizedNodeLease(container, viewLease.View, disposables);
    }

    private static bool TryParseKeyGesture(string? rawGesture, out KeyGesture? gesture)
    {
        if (string.IsNullOrWhiteSpace(rawGesture))
        {
            gesture = null;
            return false;
        }

        try
        {
            gesture = KeyGesture.Parse(rawGesture);
            return true;
        }
        catch (FormatException)
        {
            gesture = null;
            return false;
        }
    }

    internal sealed class ConstantObservable<T>(T value) : IObservable<T>
    {
        public IDisposable Subscribe(IObserver<T> observer)
        {
            observer.OnNext(value);
            return Disposable.Empty;
        }
    }
}

internal sealed class RealizedNodeLease(Control rootControl, Control slotTargetControl, IDisposable? lifetimeLease) : IDisposable
{
    public Control RootControl { get; } = rootControl;

    public Control SlotTargetControl { get; } = slotTargetControl;

    public void Dispose()
    {
        lifetimeLease?.Dispose();
    }
}

internal sealed class RealizedMenuItemLease(MenuItem menuItem, IDisposable? lifetimeLease) : IDisposable
{
    public MenuItem MenuItem { get; } = menuItem;

    public void Dispose()
    {
        lifetimeLease?.Dispose();
    }
}
