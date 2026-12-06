using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;
using Everywhere.Chat;
using Markdig;

namespace Everywhere.Views;

/// <summary>
/// A bounded preview with a font-relative minimum size and one invalidation subscription to its realized turn.
/// </summary>
public sealed partial class ChatTurnPreview : UserControl
{
    /// <summary>
    /// Defines the indexed turn displayed by this preview.
    /// </summary>
    public static readonly StyledProperty<ChatTurnNavigationIndex.Entry?> EntryProperty =
        AvaloniaProperty.Register<ChatTurnPreview, ChatTurnNavigationIndex.Entry?>(nameof(Entry));

    /// <summary>
    /// Gets or sets the indexed turn displayed by this preview.
    /// </summary>
    public ChatTurnNavigationIndex.Entry? Entry
    {
        get => GetValue(EntryProperty);
        set => SetValue(EntryProperty, value);
    }

    /// <summary>
    /// Defines the response line budget used for the overall minimum size.
    /// </summary>
    public static readonly StyledProperty<double> ResponseLineCountProperty =
        AvaloniaProperty.Register<ChatTurnPreview, double>(nameof(ResponseLineCount));

    /// <summary>
    /// Gets the response line budget, independent of streamed text wrapping.
    /// </summary>
    public double ResponseLineCount
    {
        get => GetValue(ResponseLineCountProperty);
        private set => SetValue(ResponseLineCountProperty, value);
    }

    private string? _questionSource;
    private string? _answerSource;
    private ChatTurn? _turn;
    private ChatTurnNavigationIndex? _index;
    private ChatTurnNavigationIndex.Entry? _entry;
    private int _isRefreshQueued;
    private readonly Dictionary<AssistantChatMessageTextSpan, ChatTextSubscription> _subscriptions = [];
    private readonly List<AssistantChatMessage> _assistants = [];
    private readonly List<AssistantChatMessageTextSpan> _textSpans = [];
    private readonly HashSet<AssistantChatMessageTextSpan> _answerDependencies = [];
    private readonly Dictionary<AssistantChatMessageTextSpan, bool> _statusTextDependencies = [];
    private CancellationTokenSource? _loadCancellation;

    /// <summary>
    /// Creates the preview visual tree.
    /// </summary>
    public ChatTurnPreview() => InitializeComponent();

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ObserveEntry();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Release();
        base.OnDetachedFromVisualTree(e);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != EntryProperty || VisualRoot is null) return;

        Release();
        ObserveEntry();
    }

    /// <summary>
    /// Observes the native turn. Compression and continuation keep the same preview identity.
    /// </summary>
    private void ObserveEntry()
    {
        if (Entry is not { } entry) return;
        _index = entry.Index;
        _entry = entry;
        _turn = entry.Turn;
        _turn.Invalidated += HandleTurnInvalidated;
        _index.Changed += HandleIndexChanged;
        Refresh();
    }

    private async Task LoadPreviewAsync(ChatTurnNavigationIndex.Entry entry)
    {
        var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;
        var cancellationToken = cancellation.Token;
        try
        {
            await entry.Index.Context.EnsureTurnLoadedAsync(entry.Turn, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(_loadCancellation, cancellation))
            {
                _loadCancellation = null;
            }
            cancellation.Dispose();
        }

        if (!cancellationToken.IsCancellationRequested && ReferenceEquals(_entry, entry))
        {
            Refresh();
        }
    }

    /// <summary>
    /// Stops observing the current turn so this preview can be reused for another realized entry.
    /// </summary>
    private void Release()
    {
        foreach (var subscription in _subscriptions.Values)
        {
            subscription.Dispose();
        }
        _subscriptions.Clear();
        _assistants.Clear();
        _textSpans.Clear();
        _answerDependencies.Clear();
        _statusTextDependencies.Clear();
        _loadCancellation?.Cancel();
        _loadCancellation = null;
        _questionSource = null;
        _answerSource = null;
        Question.Text = null;
        Answer.Text = null;
        Answer.IsVisible = false;
        StatusRegion.IsVisible = false;
        ResponseLineCount = 0;
        if (_index is not null) _index.Changed -= HandleIndexChanged;
        if (_turn is not null)
        {
            _turn.Invalidated -= HandleTurnInvalidated;
            _turn = null;
        }
        _index = null;
        _entry = null;
    }

    private void HandleIndexChanged() => Refresh();

    private void Refresh(bool shouldReconcileSources = true)
    {
        if (_entry is not { } entry) return;
        var nodes = entry.Turn.SelectedNodes;
        if (shouldReconcileSources && nodes.AsValueEnumerable().Any(node => !node.IsMessageLoaded))
        {
            // A retained turn can acquire a cold alternative during sync. Join whole-turn
            // loading once for this card; detaching only cancels this reader's wait.
            if (_loadCancellation is null)
            {
                LoadPreviewAsync(entry).Detach();
            }
            return;
        }

        if (shouldReconcileSources)
        {
            _assistants.Clear();
            _textSpans.Clear();
            foreach (var node in nodes)
            {
                if (node.Message is AssistantChatMessage assistant)
                {
                    _assistants.Add(assistant);
                    _textSpans.AddRange(assistant.Items.OfType<AssistantChatMessageTextSpan>());
                }
            }
        }
        var question = entry.Node.Message switch
        {
            UserChatMessage user when !string.IsNullOrWhiteSpace(user.Content) => user.Content,
            UserChatMessage user => string.Join(" · ", user.Attachments.Select(attachment => attachment.HeaderKey.ToString())),
            UserActionChatMessage action => action.HeaderKey?.ToString() ?? action.Content ?? string.Empty,
            _ => string.Empty
        };
        question = question.TruncateUtf16(512);
        var answer = new StringBuilder();
        _answerDependencies.Clear();
        foreach (var span in _textSpans)
        {
            var remaining = 768 - answer.Length - (answer.Length > 0 ? 1 : 0);
            if (remaining <= 0)
            {
                break;
            }
            _answerDependencies.Add(span);
            ObserveContent(span);
            var text = span.ContentMarkdownBuilder.GetPrefix(remaining);
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }
            if (answer.Length > 0)
            {
                answer.Append(' ');
            }
            answer.Append(text);
        }
        _statusTextDependencies.Clear();
        if (_assistants.LastOrDefault() is { } latest)
        {
            for (var index = latest.Items.Count - 1; index >= 0; index--)
            {
                if (latest.Items[index] is not AssistantChatMessageTextSpan text)
                {
                    break;
                }
                ObserveContent(text);
                _statusTextDependencies.Add(text, text.HasOutputContent);
                if (text.HasOutputContent)
                {
                    break;
                }
            }
        }

        ReconcileContentSubscriptions();
        var answerSource = answer.ToString();
        if (_questionSource != question)
        {
            _questionSource = question;
            Question.Text = Markdown.ToPlainText(question).Trim();
        }
        if (_answerSource != answerSource)
        {
            _answerSource = answerSource;
            Answer.Text = Markdown.ToPlainText(answerSource).Trim();
        }

        Answer.IsVisible = !string.IsNullOrWhiteSpace(Answer.Text);
        var (status, isError) = GetStatus(_assistants.LastOrDefault(), Answer.IsVisible);
        if (_assistants.Count == 0 && nodes.Select(node => node.Message).OfType<ActionChatMessage>().LastOrDefault() is { } pendingAction)
        {
            status = pendingAction.ErrorMessageKey?.ToString() ?? pendingAction.HeaderKey?.ToString();
            isError = pendingAction.ErrorMessageKey is not null;
        }

        Status.Text = status;
        StatusRegion.IsVisible = !string.IsNullOrWhiteSpace(status);
        StatusRegion.Classes.Set("error", isError);
        ResponseLineCount = (Answer.IsVisible ? 3 : 0) + (StatusRegion.IsVisible ? 2 : 0);
    }

    private static (string? Text, bool IsError) GetStatus(AssistantChatMessage? assistant, bool hasAnswer)
    {
        if (assistant is null) return (null, false);
        if (assistant.ErrorMessageKey is { } error) return (error.ToString().TruncateUtf16(512), true);
        var lastSpan = default(AssistantChatMessageSpan);
        for (var index = assistant.Items.Count - 1; index >= 0; index--)
        {
            var candidate = assistant.Items[index];
            if (candidate is AssistantChatMessageTextSpan { HasOutputContent: false })
            {
                continue;
            }
            lastSpan = candidate;
            break;
        }
        if (lastSpan is AssistantChatMessageFunctionCallSpan functions)
        {
            var call = functions.Items.AsValueEnumerable().LastOrDefault();
            if (call?.ErrorMessageKey is { } callError) return (callError.ToString().TruncateUtf16(512), true);
            var header = call?.HeaderKey?.ToString() ?? LocaleKey.ChatTurnPreview_ToolActivity.I18N();
            return (FormatActivityStatus(header, assistant.IsBusy), false);
        }

        if (lastSpan is AssistantChatMessageReasoningSpan)
        {
            return (FormatActivityStatus(LocaleKey.ChatMessageControl_Assistant_Reasoning.I18N(), assistant.IsBusy), false);
        }
        if (lastSpan is AssistantChatMessageImageSpan)
            return (LocaleKey.Modalities_Image.I18N(), false);
        if (lastSpan is AssistantChatMessageTextSpan && hasAnswer) return (null, false);
        return (
            assistant.IsBusy ? LocaleKey.ChatTurnPreview_Waiting.I18N() : LocaleKey.ChatPresentationRowPresenter_NoResponse.I18N(),
            false);
    }

    private static string FormatActivityStatus(string header, bool isBusy) => isBusy
        ? header
        : new StringBuilder(header).Append('\n').Append(LocaleKey.ChatPresentationRowPresenter_NoResponse.I18N()).ToString();

    private void ReconcileContentSubscriptions()
    {
        var sources = _answerDependencies.Concat(_statusTextDependencies.Keys).ToHashSet();
        foreach (var removed in _subscriptions.Keys.Except(sources).ToArray())
        {
            _subscriptions[removed].Dispose();
            _subscriptions.Remove(removed);
        }
    }

    private void ObserveContent(AssistantChatMessageTextSpan span)
    {
        if (!_subscriptions.ContainsKey(span))
        {
            // Subscribe before the first read, including sources newly exposed by clearing an
            // earlier prefix. A concurrent append is then captured now or by the queued callback.
            _subscriptions.Add(span, new ChatTextSubscription(span.ContentMarkdownBuilder, () => HandleContentChanged(span)));
        }
    }

    private void HandleContentChanged(AssistantChatMessageTextSpan span)
    {
        if (_answerDependencies.Contains(span) ||
            _statusTextDependencies.TryGetValue(span, out var hadContent) && span.HasOutputContent != hadContent)
        {
            Refresh(shouldReconcileSources: false);
        }
    }

    private void HandleTurnInvalidated(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _isRefreshQueued, 1) != 0)
        {
            return;
        }
        Dispatcher.UIThread.Post(
            () =>
            {
                Interlocked.Exchange(ref _isRefreshQueued, 0);
                Refresh();
            },
            DispatcherPriority.Background);
    }
}
