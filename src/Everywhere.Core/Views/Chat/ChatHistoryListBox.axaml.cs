using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Selection;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Everywhere.Chat;
using Everywhere.Collections;
using ShadUI;

namespace Everywhere.Views;

/// <summary>
/// Displays history sections in one selection model. Only conversation rows are selectable;
/// the active conversation belongs to the manager even when its row is not visible.
/// </summary>
public sealed partial class ChatHistoryListBox : ListBox
{
    /// <summary>
    /// Identifies the manager that supplies history and owns navigation.
    /// </summary>
    public static readonly StyledProperty<IChatContextManager?> ContextManagerProperty =
        AvaloniaProperty.Register<ChatHistoryListBox, IChatContextManager?>(nameof(ContextManager));

    /// <summary>
    /// Identifies the <see cref="ConversationActivated"/> routed event.
    /// </summary>
    public static readonly RoutedEvent<RoutedEventArgs> ConversationActivatedEvent =
        RoutedEvent.Register<ChatHistoryListBox, RoutedEventArgs>(nameof(ConversationActivated), RoutingStrategies.Bubble);

    /// <summary>
    /// Occurs when the user explicitly activates a conversation item in the list.
    /// </summary>
    public event EventHandler<RoutedEventArgs>? ConversationActivated
    {
        add => AddHandler(ConversationActivatedEvent, value);
        remove => RemoveHandler(ConversationActivatedEvent, value);
    }

    /// <summary>
    /// Gets or sets the source of the visible history and the current conversation.
    /// </summary>
    public IChatContextManager? ContextManager
    {
        get => GetValue(ContextManagerProperty);
        set => SetValue(ContextManagerProperty, value);
    }

    /// <inheritdoc />
    protected override Type StyleKeyOverride => typeof(ListBox);

    internal ChatWindowViewModel? ViewModel => DataContext as ChatWindowViewModel;

    private readonly HistorySelectionModel _historySelection;
    private IChatContextManager? _manager;
    private IDisposable? _sectionSubscription;
    private ListBoxItem? _pressedActivatedItem;
    private bool _isReflectingCurrent;
    private bool _raisedActivationInSelectionChange;

    /// <summary>
    /// Creates a history list with separate section and conversation containers.
    /// </summary>
    public ChatHistoryListBox()
    {
        Selection = _historySelection = new HistorySelectionModel(this);
        SelectionChanged += HandleSelectionChanged;
        InitializeComponent();
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        BindHistory(ContextManager);
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        BindHistory(null);
        base.OnDetachedFromVisualTree(e);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ContextManagerProperty && this.IsAttachedToVisualTree()) BindHistory(ContextManager);
    }

    /// <inheritdoc />
    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey)
    {
        if (item is not ChatHistorySection) return base.NeedsContainerOverride(item, index, out recycleKey);

        recycleKey = typeof(ChatHistorySection);
        return true;
    }

    /// <inheritdoc />
    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey)
    {
        return item is ChatHistorySection ? new ContentPresenter { Focusable = false } : base.CreateContainerForItemOverride(item, index, recycleKey);
    }

    /// <inheritdoc />
    protected override bool ShouldTriggerSelection(Visual selectable, PointerEventArgs eventArgs)
    {
        if (eventArgs.Properties.PointerUpdateKind is PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased)
        {
            return false;
        }

        return base.ShouldTriggerSelection(selectable, eventArgs);
    }

    /// <inheritdoc />
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        _raisedActivationInSelectionChange = false;
        _pressedActivatedItem = null;

        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed &&
            e.Source is Visual source &&
            !IsInsideInteractiveChild(source) &&
            source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { DataContext: ChatMetadata } item)
        {
            _pressedActivatedItem = item;
        }

        base.OnPointerPressed(e);
    }

    /// <inheritdoc />
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);

        var pressedItem = _pressedActivatedItem;
        var raisedInSelection = _raisedActivationInSelectionChange;
        _pressedActivatedItem = null;
        _raisedActivationInSelectionChange = false;

        if (e.InitialPressMouseButton != MouseButton.Left ||
            raisedInSelection ||
            pressedItem is null ||
            pressedItem.DataContext is not ChatMetadata metadata ||
            !ReferenceEquals(SelectedItem, metadata))
        {
            return;
        }

        if (e.Source is Visual source && IsInsideInteractiveChild(source))
        {
            return;
        }

        var localPoint = e.GetPosition(pressedItem);
        if (new Rect(pressedItem.Bounds.Size).Contains(localPoint))
        {
            RaiseConversationActivated();
        }
    }

    /// <inheritdoc />
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (!e.Handled &&
            e.Key == Key.Enter &&
            e.KeyModifiers == KeyModifiers.None &&
            SelectedItem is ChatMetadata &&
            e.Source is Visual source &&
            !IsInsideInteractiveChild(source))
        {
            RaiseConversationActivated();
        }
    }

    private void BindHistory(IChatContextManager? manager)
    {
        if (ReferenceEquals(_manager, manager)) return;
        if (_manager is not null) _manager.PropertyChanged -= HandleManagerPropertyChanged;
        _manager = null;
        _sectionSubscription?.Dispose();
        _sectionSubscription = null;
        ItemsSource = null;
        if (manager is null) return;

        // Each segment is the section heading followed by its live, sorted metadata list.
        // CompositeCollection translates child notifications to offsets in the single ListBox.
        var groups = manager.AllHistory
            .ToObservableChangeSet<IReadOnlyBindableList<ChatHistorySection>, ChatHistorySection>()
            .Transform(static section => new CompositeCollection
            {
                Items = { section, new CompositeCollection { ItemsSource = section.Items } }
            })
            .BindEx(out _sectionSubscription);

        ItemsSource = new CompositeCollection { ItemsSource = groups };
        _manager = manager;
        manager.PropertyChanged += HandleManagerPropertyChanged;
        ReflectCurrent();
    }

    private void HandleManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IChatContextManager.CurrentMetadata)) ReflectCurrent();
    }

    private void ReflectCurrent()
    {
        var current = _manager?.CurrentMetadata;
        if (ReferenceEquals(_historySelection.SelectedItem, current))
        {
            return;
        }

        _isReflectingCurrent = true;
        try
        {
            _historySelection.SelectedItem = current;
        }
        finally
        {
            _isReflectingCurrent = false;
        }
    }

    private void HandleSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isReflectingCurrent || !ReferenceEquals(e.Source, this) || _historySelection.IsChangingRows || _manager is not { } manager)
        {
            return;
        }

        if (SelectedItem is not ChatMetadata requested)
        {
            ReflectCurrent();
            return;
        }

        if (!ReferenceEquals(requested, manager.CurrentMetadata))
        {
            manager.CurrentMetadata = requested;
        }

        _raisedActivationInSelectionChange = true;
        RaiseConversationActivated();
    }

    private void RaiseConversationActivated() => RaiseEvent(new RoutedEventArgs(ConversationActivatedEvent, this));

    private bool IsInsideInteractiveChild(Visual? source)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, this))
        {
            if (current is ListBoxItem)
            {
                return false;
            }

            if (current is Button or MenuItem or TextBox)
            {
                return true;
            }

            current = current.GetVisualParent();
        }

        return false;
    }

    private sealed class HistorySelectionModel(ChatHistoryListBox owner) : SelectionModel<object>
    {
        public bool IsChangingRows { get; private set; }

        protected override void OnSourceCollectionChangeStarted()
        {
            IsChangingRows = true;
            base.OnSourceCollectionChangeStarted();
        }

        protected override void OnSourceCollectionChangeFinished()
        {
            try
            {
                // Avalonia must first finish adjusting selection indices. A row reappearing
                // after a refresh or search is a presentation change, never a navigation.
                base.OnSourceCollectionChangeFinished();
                owner.ReflectCurrent();
            }
            finally
            {
                IsChangingRows = false;
            }
        }
    }
}
