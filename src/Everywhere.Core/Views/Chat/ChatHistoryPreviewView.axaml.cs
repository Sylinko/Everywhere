using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Everywhere.Chat;

namespace Everywhere.Views;

/// <summary>
/// Displays a chat history item's full title alongside a lazily loaded preview of its last turn.
/// </summary>
public sealed partial class ChatHistoryPreviewView : UserControl
{
    /// <summary>
    /// Defines the <see cref="ContextManager"/> property.
    /// </summary>
    public static readonly StyledProperty<IChatContextManager?> ContextManagerProperty =
        AvaloniaProperty.Register<ChatHistoryPreviewView, IChatContextManager?>(nameof(ContextManager));

    /// <summary>
    /// Defines the <see cref="Metadata"/> property.
    /// </summary>
    public static readonly StyledProperty<ChatMetadata?> MetadataProperty =
        AvaloniaProperty.Register<ChatHistoryPreviewView, ChatMetadata?>(nameof(Metadata));

    /// <summary>
    /// Gets or sets the manager used to read the conversation's last-turn preview.
    /// </summary>
    public IChatContextManager? ContextManager
    {
        get => GetValue(ContextManagerProperty);
        set => SetValue(ContextManagerProperty, value);
    }

    /// <summary>
    /// Gets or sets the conversation metadata displayed by this preview.
    /// </summary>
    public ChatMetadata? Metadata
    {
        get => GetValue(MetadataProperty);
        set => SetValue(MetadataProperty, value);
    }

    private const int SkeletonRevealDelayMilliseconds = 120;

    private ChatMetadata? _observedMetadata;
    private CancellationTokenSource? _loadCancellation;
    private bool _isPendingLoad;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChatHistoryPreviewView"/> class.
    /// </summary>
    public ChatHistoryPreviewView()
    {
        InitializeComponent();
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (Metadata is not { } metadata)
        {
            return;
        }

        ObserveMetadata(metadata);
        Topic.Text = metadata.ActualTopic;
        if (_isPendingLoad && _loadCancellation is null && ContextManager is { } manager)
        {
            if (manager.TryGetLastTurnPreview(metadata, out var cached))
            {
                _isPendingLoad = false;
                ApplySnapshot(cached);
                return;
            }

            LoadPreviewAsync(manager, metadata).Detach();
        }
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelLoad();
        ObserveMetadata(null);
        base.OnDetachedFromVisualTree(e);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ContextManagerProperty || change.Property == MetadataProperty)
        {
            RefreshTarget();
        }
    }

    private void RefreshTarget()
    {
        CancelLoad();
        _isPendingLoad = false;

        if (Metadata is not { } metadata)
        {
            ObserveMetadata(null);
            Topic.Text = null;
            ResetTurnVisuals();
            return;
        }

        ObserveMetadata(metadata);
        Topic.Text = metadata.ActualTopic;

        if (ContextManager is not { } manager)
        {
            ResetTurnVisuals();
            return;
        }

        // Resolve cached or live in-memory previews synchronously so tooltip measurement sees final bounds immediately.
        if (manager.TryGetLastTurnPreview(metadata, out var cached))
        {
            ApplySnapshot(cached);
            return;
        }

        ShowLoadingPlaceholder();
        _isPendingLoad = true;
        if (this.IsAttachedToVisualTree())
        {
            LoadPreviewAsync(manager, metadata).Detach();
        }
    }

    private async Task LoadPreviewAsync(IChatContextManager manager, ChatMetadata metadata)
    {
        var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;
        var cancellationToken = cancellation.Token;
        using var revealCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        RevealSkeletonAfterDelayAsync(manager, metadata, revealCancellation.Token).Detach();

        try
        {
            var snapshot = await manager.GetLastTurnPreviewAsync(metadata, cancellationToken);
            // ReSharper disable once MethodHasAsyncOverload
            revealCancellation.Cancel();
            if (cancellationToken.IsCancellationRequested ||
                !ReferenceEquals(ContextManager, manager) ||
                !ReferenceEquals(Metadata, metadata) ||
                !this.IsAttachedToVisualTree())
            {
                return;
            }

            _isPendingLoad = false;
            ApplySnapshot(snapshot, animateReveal: true, manager, metadata);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            // ReSharper disable once MethodHasAsyncOverload
            revealCancellation.Cancel();
            if (ReferenceEquals(_loadCancellation, cancellation))
            {
                _loadCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private async Task RevealSkeletonAfterDelayAsync(
        IChatContextManager manager,
        ChatMetadata metadata,
        CancellationToken cancellationToken)
    {
        try
        {
            // Keep placeholder bounds reserved immediately while delaying visible skeleton bars so fast reads never flash.
            await Task.Delay(SkeletonRevealDelayMilliseconds, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (cancellationToken.IsCancellationRequested ||
            !ReferenceEquals(ContextManager, manager) ||
            !ReferenceEquals(Metadata, metadata) ||
            !this.IsAttachedToVisualTree() ||
            !SkeletonPanel.IsVisible)
        {
            return;
        }

        Divider.Opacity = 1d;
        SkeletonPanel.Opacity = 1d;
    }

    private void ResetTurnVisuals()
    {
        SkeletonPanel.IsVisible = false;
        SkeletonPanel.Opacity = 0d;
        Divider.IsVisible = false;
        Divider.Opacity = 0d;
        TurnContentPanel.IsVisible = false;
        TurnContentPanel.Opacity = 0d;
        Question.Text = null;
        Question.IsVisible = false;
        Answer.Text = null;
        Answer.IsVisible = false;
        Status.Text = null;
        StatusRegion.IsVisible = false;
        StatusRegion.Classes.Set("error", false);
    }

    private void ShowLoadingPlaceholder()
    {
        Divider.IsVisible = true;
        Divider.Opacity = 0d;
        SkeletonPanel.IsVisible = true;
        SkeletonPanel.Opacity = 0d;
        TurnContentPanel.IsVisible = false;
        TurnContentPanel.Opacity = 0d;
    }

    private void ApplySnapshot(
        ChatTurnPreviewSnapshot? snapshot,
        bool animateReveal = false,
        IChatContextManager? expectedManager = null,
        ChatMetadata? expectedMetadata = null)
    {
        SkeletonPanel.IsVisible = false;
        SkeletonPanel.Opacity = 0d;
        if (snapshot is null || !snapshot.HasContent)
        {
            ResetTurnVisuals();
            return;
        }

        Question.Text = snapshot.Question;
        Question.IsVisible = !string.IsNullOrWhiteSpace(snapshot.Question);

        Answer.Text = snapshot.Answer;
        Answer.IsVisible = snapshot.HasAnswer;

        Status.Text = snapshot.Status;
        StatusRegion.IsVisible = snapshot.HasStatus;
        StatusRegion.Classes.Set("error", snapshot.IsError);

        Divider.IsVisible = true;
        TurnContentPanel.IsVisible = true;

        if (animateReveal)
        {
            TurnContentPanel.Opacity = 0d;
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (ReferenceEquals(ContextManager, expectedManager) &&
                        ReferenceEquals(Metadata, expectedMetadata) &&
                        TurnContentPanel.IsVisible)
                    {
                        Divider.Opacity = 1d;
                        TurnContentPanel.Opacity = 1d;
                    }
                },
                DispatcherPriority.Render);
            return;
        }

        Divider.Opacity = 1d;
        TurnContentPanel.Opacity = 1d;
    }

    private void ObserveMetadata(ChatMetadata? metadata)
    {
        if (ReferenceEquals(_observedMetadata, metadata))
        {
            return;
        }

        if (_observedMetadata is not null)
        {
            _observedMetadata.PropertyChanged -= HandleMetadataPropertyChanged;
        }

        _observedMetadata = metadata;
        if (_observedMetadata is not null)
        {
            _observedMetadata.PropertyChanged += HandleMetadataPropertyChanged;
        }
    }

    private void HandleMetadataPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is ChatMetadata metadata &&
            e.PropertyName is nameof(ChatMetadata.Topic) or nameof(ChatMetadata.ActualTopic) or nameof(ChatMetadata.IsTemporary))
        {
            Topic.Text = metadata.ActualTopic;
        }
    }

    private void CancelLoad()
    {
        if (_loadCancellation is not { } cancellation)
        {
            return;
        }

        _loadCancellation = null;
        cancellation.Cancel();
    }
}
