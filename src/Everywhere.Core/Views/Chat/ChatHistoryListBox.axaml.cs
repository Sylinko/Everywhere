using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Selection;
using Avalonia.Controls.Templates;
using Avalonia.Input;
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
    /// Gets or sets the source of the visible history and the current conversation.
    /// </summary>
    public IChatContextManager? ContextManager
    {
        get => GetValue(ContextManagerProperty);
        set => SetValue(ContextManagerProperty, value);
    }

    /// <summary>
    /// Gets the shared tooltip template reused by every conversation row in this list.
    /// </summary>
    public IDataTemplate PreviewTemplate { get; }

    /// <inheritdoc />
    protected override Type StyleKeyOverride => typeof(ListBox);

    internal ChatWindowViewModel? ViewModel => DataContext as ChatWindowViewModel;

    private const int PreviewPrefetchRadius = 3;

    private readonly HistorySelectionModel _historySelection;
    private IChatContextManager? _manager;
    private IDisposable? _sectionSubscription;
    private ChatMetadata? _hoveredMetadata;
    private CancellationTokenSource? _prefetchCancellation;
    private bool _isReflectingCurrent;

    /// <summary>
    /// Creates a history list with separate section and conversation containers.
    /// </summary>
    public ChatHistoryListBox()
    {
        PreviewTemplate = new FuncDataTemplate<ChatMetadata>(
            (metadata, _) => new ChatHistoryPreviewView
            {
                ContextManager = ContextManager,
                Metadata = metadata
            });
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
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        if (e.Source is Visual source &&
            source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { DataContext: ChatMetadata metadata } item)
        {
            if (!ReferenceEquals(metadata, _hoveredMetadata))
            {
                _hoveredMetadata = metadata;
                StartPreviewPrefetch(metadata, item);
            }
        }
        else if (_hoveredMetadata is not null)
        {
            _hoveredMetadata = null;
            CancelPreviewPrefetch();
        }
    }

    /// <inheritdoc />
    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);

        _hoveredMetadata = null;
        CancelPreviewPrefetch();
    }

    private void BindHistory(IChatContextManager? manager)
    {
        if (ReferenceEquals(_manager, manager)) return;
        CancelPreviewPrefetch();
        _hoveredMetadata = null;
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
    }

    private void StartPreviewPrefetch(ChatMetadata primary, ListBoxItem item)
    {
        CancelPreviewPrefetch();
        if (_manager is not { } manager)
        {
            return;
        }

        var candidates = new List<ChatMetadata>(1 + PreviewPrefetchRadius * 2);
        if (!manager.TryGetLastTurnPreview(primary, out _))
        {
            candidates.Add(primary);
        }

        var index = IndexFromContainer(item);
        if (index >= 0)
        {
            var itemCount = ItemCount;
            for (var offset = 1; offset <= PreviewPrefetchRadius; offset++)
            {
                AddCandidate(index + offset);
                AddCandidate(index - offset);
            }

            void AddCandidate(int candidateIndex)
            {
                if (candidateIndex >= 0 &&
                    candidateIndex < itemCount &&
                    Items[candidateIndex] is ChatMetadata neighbor &&
                    !manager.TryGetLastTurnPreview(neighbor, out _))
                {
                    candidates.Add(neighbor);
                }
            }
        }

        if (candidates.Count == 0)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _prefetchCancellation = cancellation;
        PrefetchPreviewsAsync(manager, candidates, cancellation).Detach();
    }

    private async Task PrefetchPreviewsAsync(
        IChatContextManager manager,
        List<ChatMetadata> candidates,
        CancellationTokenSource cancellation)
    {
        var cancellationToken = cancellation.Token;
        try
        {
            foreach (var metadata in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await manager.GetLastTurnPreviewAsync(metadata, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_prefetchCancellation, cancellation))
            {
                _prefetchCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private void CancelPreviewPrefetch()
    {
        if (_prefetchCancellation is not { } cancellation)
        {
            return;
        }

        _prefetchCancellation = null;
        cancellation.Cancel();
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
