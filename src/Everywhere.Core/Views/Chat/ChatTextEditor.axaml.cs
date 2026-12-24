using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Everywhere.Patches.Contracts.Views;
using Everywhere.Utilities;
using LiveMarkdown.Avalonia;
using Serilog;

namespace Everywhere.Views;

/// <summary>
/// A control that provides a text editor with a leading inline object.
/// </summary>
[TemplatePart("PART_TextEditor", typeof(TextEditor), IsRequired = true)]
public class ChatTextEditor : TemplatedControl
{
    /// <summary>
    /// The document position reserved for the leading inline object.
    /// </summary>
    public const char ObjectReplacementCharacter = MarkdownTextProjection.ObjectReplacementCharacter;

    /// <summary>
    /// The maximum number of lines shown before scrolling when the editor is in automatic height mode.
    /// </summary>
    public const int DefaultMaxAutoGrowLines = 5;

    private const double FallbackLineHeight = 21d;

    public static readonly StyledProperty<double> DefaultLineHeightProperty =
        AvaloniaProperty.Register<ChatTextEditor, double>(nameof(DefaultLineHeight), FallbackLineHeight);

    public static readonly StyledProperty<double?> PreferredEditorHeightProperty =
        AvaloniaProperty.Register<ChatTextEditor, double?>(nameof(PreferredEditorHeight));

    public static readonly StyledProperty<double> MaxEditorHeightProperty =
        AvaloniaProperty.Register<ChatTextEditor, double>(nameof(MaxEditorHeight), double.PositiveInfinity);

    public static readonly DirectProperty<ChatTextEditor, string?> TextProperty =
        AvaloniaProperty.RegisterDirect<ChatTextEditor, string?>(
            nameof(Text),
            o => o.Text,
            (o, v) => o.Text = v);

    public string? Text
    {
        get => _text;
        set
        {
            if (_isTextChanging) return;
            if (string.Equals(_text, value, StringComparison.Ordinal)) return;

            _isTextChanging = true;
            try
            {
                _textEditor?.Text = CreateDocumentText(value);
                SetAndRaise(TextProperty, ref _text, value);
            }
            finally
            {
                _isTextChanging = false;
            }
        }
    }

    /// <summary>
    /// Gets or sets the baseline height of a single editor line used for minimum height and automatic growth limits.
    /// </summary>
    public double DefaultLineHeight
    {
        get => GetValue(DefaultLineHeightProperty);
        set => SetValue(DefaultLineHeightProperty, value);
    }

    /// <summary>
    /// Gets or sets the preferred minimum height of the inner text editor in device-independent pixels.
    /// When below the automatic growth limit, the editor still grows with content up to <see cref="DefaultMaxAutoGrowLines"/>.
    /// A <see langword="null"/> value keeps the editor in default automatic height mode.
    /// </summary>
    public double? PreferredEditorHeight
    {
        get => GetValue(PreferredEditorHeightProperty);
        set => SetValue(PreferredEditorHeightProperty, value);
    }

    /// <summary>
    /// Gets or sets the maximum display height of the inner text editor without overwriting <see cref="PreferredEditorHeight"/>.
    /// </summary>
    public double MaxEditorHeight
    {
        get => GetValue(MaxEditorHeightProperty);
        set => SetValue(MaxEditorHeightProperty, value);
    }

    internal double MinEditorHeight =>
        double.IsFinite(DefaultLineHeight) && DefaultLineHeight > 0d ? DefaultLineHeight : FallbackLineHeight;

    internal double ActualEditorHeight =>
        _textEditor is { Bounds.Height: > 0d } editor ? editor.Bounds.Height : MinEditorHeight;

    /// <summary>
    /// Gets or sets a non-persisted maximum height cap applied when the user drags downward
    /// below the current natural auto-grown content height.
    /// </summary>
    internal double? TemporaryMaxEditorHeight
    {
        get => _temporaryMaxEditorHeight;
        set
        {
            var normalized = value is > 0d && double.IsFinite(value.Value) ? value : null;
            if (Nullable.Equals(_temporaryMaxEditorHeight, normalized))
            {
                return;
            }

            _temporaryMaxEditorHeight = normalized;
            _isPendingTemporaryCapFitCheck = false;
            UpdateEditorHeightConstraints();
        }
    }

    public static readonly StyledProperty<int> MaxLengthProperty =
        TextBox.MaxLengthProperty.AddOwner<ChatTextEditor>();

    public int MaxLength
    {
        get => GetValue(MaxLengthProperty);
        set => SetValue(MaxLengthProperty, value);
    }

    public static readonly StyledProperty<string?> PlaceholderTextProperty =
        AvaloniaProperty.Register<ChatTextEditor, string?>(nameof(PlaceholderText));

    public string? PlaceholderText
    {
        get => GetValue(PlaceholderTextProperty);
        set => SetValue(PlaceholderTextProperty, value);
    }

    public string SelectedText
    {
        set => _textEditor?.SelectedText = value;
    }

    public static readonly StyledProperty<object?> LeadingContentProperty =
        AvaloniaProperty.Register<ChatTextEditor, object?>(nameof(LeadingContent));

    public object? LeadingContent
    {
        get => GetValue(LeadingContentProperty);
        set => SetValue(LeadingContentProperty, value);
    }

    public static readonly StyledProperty<IDataTemplate?> LeadingContentTemplateProperty =
        AvaloniaProperty.Register<ChatTextEditor, IDataTemplate?>(nameof(LeadingContentTemplate));

    public IDataTemplate? LeadingContentTemplate
    {
        get => GetValue(LeadingContentTemplateProperty);
        set => SetValue(LeadingContentTemplateProperty, value);
    }

    public static readonly DirectProperty<ChatTextEditor, bool> IsComposingProperty =
        AvaloniaProperty.RegisterDirect<ChatTextEditor, bool>(
            nameof(IsComposing),
            o => o.IsComposing);

    /// <summary>
    /// Gets whether an inline composition session or native IME preedit is currently active.
    /// </summary>
    public bool IsComposing => _isComposing;

    private IDisposable? _textChangedSubscription;
    private TextEditor? _textEditor;
    private bool _isTextChanging;
    private string? _text;
    private bool _isComposing;
    private double? _temporaryMaxEditorHeight;
    private bool _isPendingTemporaryCapFitCheck;
    private ChatTextCompositionSession? _activeComposition;

    static ChatTextEditor()
    {
        AffectsMeasure<ChatTextEditor>(
            PlaceholderTextProperty,
            TextProperty,
            LeadingContentProperty,
            FontFamilyProperty,
            FontSizeProperty,
            FontStyleProperty,
            FontWeightProperty,
            FontStretchProperty);
    }

    public ChatTextEditor()
    {
        AddHandler(PreeditChangedEventRegistry.PreeditChangedEvent, HandlePreeditChanged, RoutingStrategies.Bubble);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);

        DisposeHelper.DisposeToDefault(ref _textChangedSubscription);

        if (_textEditor != null)
        {
            _textEditor.TextArea.TextView.ElementGenerators.Clear();
            _textEditor.TextArea.TextView.BackgroundRenderers.Clear();
        }

        _textEditor = e.NameScope.Find<TextEditor>("PART_TextEditor").NotNull();
        _textEditor.Text = CreateDocumentText(_text);
        _textEditor.TextArea.TextView.ElementGenerators.Add(new LeadingContentElementGenerator(this, _textEditor));
        _textEditor.TextArea.TextView.ElementGenerators.Add(new CompositionElementGenerator(this));
        _textEditor.TextArea.TextView.BackgroundRenderers.Add(new PlaceholderTextRenderer(this, _textEditor));

        _textEditor.TextChanged += HandleTextEditorTextChanged;
        _textChangedSubscription = Disposable.Create(() => _textEditor.TextChanged -= HandleTextEditorTextChanged);

        _textEditor.AddDisposableHandler(
            KeyDownEvent,
            HandleTextEditorKeyDownClipboard,
            RoutingStrategies.Tunnel);

        _activeComposition?.AttachToEditor(_textEditor);
        UpdateEditorHeightConstraints();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        if (_isPendingTemporaryCapFitCheck)
        {
            _isPendingTemporaryCapFitCheck = false;
            if (_temporaryMaxEditorHeight is { } tempMax && double.IsFinite(tempMax) && tempMax > 0d)
            {
                var clampedCap = Math.Clamp(tempMax, MinEditorHeight, GetEffectiveMaxEditorHeight());
                if (GetNaturalContentHeight() <= clampedCap + 0.5d)
                {
                    _temporaryMaxEditorHeight = null;
                    UpdateEditorHeightConstraints(shouldInvalidateMeasure: false);
                    size = base.MeasureOverride(availableSize);
                }
            }
        }

        if (_textEditor is not { } editor || PlaceholderTextRenderer.GetLayout(this, editor, PlaceholderText) is not { } layout) return size;

        // AvaloniaEdit measures the empty document before drawing its background. Fallback glyphs in the
        // placeholder can extend below that line, especially when an inline object shifts the text origin.
        var editorHeight = Math.Min(editor.MaxHeight, layout.Origin.Y + layout.Text.Height);
        return new Size(size.Width, Math.Max(size.Height, Padding.Top + editorHeight + Padding.Bottom));
    }

    private void HandleTextEditorTextChanged(object? sender, EventArgs e)
    {
        if (sender is not TextEditor textEditor) return;

        if (LeadingContent != null)
        {
            var document = textEditor.Document;
            if (document == null || document.TextLength == 0 || document.GetCharAt(0) != ObjectReplacementCharacter)
            {
                LeadingContent = null;
                ClearValue(LeadingContentProperty);
            }
        }

        _isTextChanging = true;
        try
        {
            SetAndRaise(TextProperty, ref _text, RemoveLeadingObjectCharacter(textEditor.Text));
            RaiseEvent(new TextChangedEventArgs(TextBox.TextChangedEvent, this)); // For ChatWindow Handling
        }
        finally
        {
            _isTextChanging = false;
        }

        if (_temporaryMaxEditorHeight is null)
        {
            return;
        }

        if (IsVisuallyEmpty())
        {
            _temporaryMaxEditorHeight = null;
            _isPendingTemporaryCapFitCheck = false;
            UpdateEditorHeightConstraints();
        }
        else
        {
            _isPendingTemporaryCapFitCheck = true;
            InvalidateMeasure();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == LeadingContentProperty && _textEditor != null)
        {
            var hasLeading = change.NewValue != null;
            var document = _textEditor.Document;
            if (document == null) return;

            if (hasLeading)
            {
                if (document.TextLength == 0 || document.GetCharAt(0) != ObjectReplacementCharacter)
                {
                    document.Insert(0, ObjectReplacementCharacter.ToString());
                }
                else
                {
                    // \uFFFC is already present, just redraw visual lines to recreate the inline object with new context
                    _textEditor.TextArea.TextView.Redraw();
                }
            }
            else
            {
                if (document.TextLength > 0 && document.GetCharAt(0) == ObjectReplacementCharacter)
                {
                    document.Remove(0, 1);
                }
            }

            RefreshTextViewVisuals();
        }
        else if (change.Property == PlaceholderTextProperty && _textEditor != null)
        {
            RefreshTextViewVisuals();
        }
        else if (change.Property == PreferredEditorHeightProperty ||
                 change.Property == MaxEditorHeightProperty ||
                 change.Property == DefaultLineHeightProperty)
        {
            UpdateEditorHeightConstraints();
        }
    }

    internal double GetEffectiveMaxEditorHeight()
    {
        var minHeight = MinEditorHeight;
        return double.IsFinite(MaxEditorHeight) && MaxEditorHeight > 0d
            ? Math.Max(minHeight, MaxEditorHeight)
            : double.PositiveInfinity;
    }

    internal double GetNaturalContentHeight()
    {
        if (_textEditor is not { Document: { } document } editor)
        {
            return MinEditorHeight;
        }

        var textView = editor.TextArea.TextView;
        var chromeHeight = editor.Padding.Top + editor.Padding.Bottom + editor.BorderThickness.Top + editor.BorderThickness.Bottom;
        if (double.IsFinite(textView.DocumentHeight) && textView.DocumentHeight > 0d)
        {
            return Math.Max(MinEditorHeight, textView.DocumentHeight + chromeHeight);
        }

        return Math.Max(MinEditorHeight, document.LineCount * MinEditorHeight + chromeHeight);
    }

    private void UpdateEditorHeightConstraints(bool shouldInvalidateMeasure = true)
    {
        if (_textEditor is not { } editor)
        {
            return;
        }

        var minHeight = MinEditorHeight;
        var effectiveMax = GetEffectiveMaxEditorHeight();
        var autoGrowCap = Math.Min(minHeight * DefaultMaxAutoGrowLines, effectiveMax);
        var clampedPreferred = PreferredEditorHeight is { } preferred && double.IsFinite(preferred) && preferred > 0d
            ? Math.Clamp(preferred, minHeight, effectiveMax)
            : 0d;
        var hasPreferred = clampedPreferred > 0d;

        editor.Height = double.NaN;

        if (_temporaryMaxEditorHeight is { } tempMax && double.IsFinite(tempMax) && tempMax > 0d)
        {
            var clampedCap = Math.Clamp(tempMax, minHeight, effectiveMax);
            editor.MinHeight = hasPreferred ? Math.Min(clampedPreferred, clampedCap) : 0d;
            editor.MaxHeight = clampedCap;
        }
        else
        {
            // Preserve MinHeight = 0 when PreferredEditorHeight is null so default resting height
            // (including compact/toolbar modes) remains identical to AvaloniaEdit's natural single-line height.
            editor.MinHeight = hasPreferred ? clampedPreferred : 0d;
            editor.MaxHeight = hasPreferred ? Math.Max(clampedPreferred, autoGrowCap) : autoGrowCap;
        }

        if (shouldInvalidateMeasure)
        {
            InvalidateMeasure();
        }
    }

    /// <summary>
    /// Begins an exclusive inline composition session at the current caret or selection.
    /// Must be called on the UI thread; dispose the returned session to restore editor input.
    /// </summary>
    public IChatTextCompositionSession BeginComposition()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_activeComposition is not null)
        {
            throw new InvalidOperationException("A composition session is already active.");
        }

        var session = new ChatTextCompositionSession(this);
        _activeComposition = session;
        session.AttachToEditor(_textEditor);
        UpdateIsComposing();
        RefreshTextViewVisuals();
        return session;
    }

    internal bool IsVisuallyEmpty()
    {
        if (_textEditor?.Document is not { } document) return true;
        if (!string.IsNullOrWhiteSpace(_activeComposition?.PreviewText)) return false;
        if (!string.IsNullOrWhiteSpace(PreeditText)) return false;

        for (var i = 0; i < document.TextLength; i++)
        {
            if (document.GetCharAt(i) != ObjectReplacementCharacter) return false;
        }

        return true;
    }

    internal bool TryGetCompositionPreview(out int offset, [NotNullWhen(true)] out string? previewText)
    {
        if (_activeComposition is { } session)
        {
            return session.TryGetPreview(out offset, out previewText);
        }

        offset = 0;
        previewText = null;
        return false;
    }

    private int GetMinimumEditableOffset(TextDocument document) =>
        LeadingContent is not null && document.TextLength > 0 && document.GetCharAt(0) == ObjectReplacementCharacter ? 1 : 0;

    private void RefreshTextViewVisuals()
    {
        if (_textEditor is not { } textEditor) return;

        textEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
        textEditor.TextArea.TextView.Redraw();
    }

    private void UpdateIsComposing()
    {
        var isComposing = _activeComposition is not null || !string.IsNullOrEmpty(PreeditText);
        SetAndRaise(IsComposingProperty, ref _isComposing, isComposing);
    }

    public void Focus()
    {
        _textEditor?.TextArea.Focus();
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);

        _textEditor?.SelectionStart = _textEditor.Document.TextLength;
    }

    public async void Copy()
    {
        try
        {
            if (_textEditor is not { } textEditor) return;

            var clipboard = TopLevel.GetTopLevel(textEditor)?.Clipboard;
            if (clipboard is null) return;

            var selectionText = RemoveLeadingObjectCharacter(textEditor.SelectedText);
            if (!string.IsNullOrEmpty(selectionText))
            {
                await clipboard.SetTextAsync(selectionText);
            }
        }
        catch (Exception ex)
        {
            Log.ForContext<ChatTextEditor>().Information(ex, "Failed to copy");
        }
    }

    public async void Cut()
    {
        try
        {
            if (_textEditor is not { } textEditor) return;

            var clipboard = TopLevel.GetTopLevel(textEditor)?.Clipboard;
            if (clipboard is null) return;

            var selectionText = RemoveLeadingObjectCharacter(textEditor.SelectedText);
            var start = textEditor.SelectionStart;
            var length = textEditor.SelectionLength;
            textEditor.Document.Remove(start, length);

            if (!string.IsNullOrEmpty(selectionText))
            {
                await clipboard.SetTextAsync(selectionText);
            }
        }
        catch (Exception ex)
        {
            Log.ForContext<ChatTextEditor>().Information(ex, "Failed to cut");
        }
    }

    public async void Paste()
    {
        try
        {
            if (_textEditor is not { Document: { } document, TextArea: { } textArea } textEditor) return;

            var clipboard = TopLevel.GetTopLevel(textEditor)?.Clipboard;
            if (clipboard is null) return;

            var pastingEvent = new RoutedEventArgs(TextBox.PastingFromClipboardEvent, this);
            RaiseEvent(pastingEvent);
            if (pastingEvent.Handled) return;

            // Images and files are taken by the PastingFromClipboard handler as chat attachments, so their
            // textual representation must not be inserted: macOS, for example, also offers the path of a
            // copied file as plain text. Rich payloads that carry meaningful text next to a thumbnail, like
            // a copy from Office, keep inserting that text.
            var formats = await clipboard.GetDataFormatsAsync();
            if (formats.Contains(DataFormat.File) ||
                formats.Contains(DataFormat.Bitmap) && !formats.Contains(DataFormat.Text)) return;

            document.BeginUpdate();
            try
            {
                var text = await clipboard.TryGetTextAsync();
                if (text.IsNullOrEmpty()) return;

                text = text.Replace(ObjectReplacementCharacter.ToString(), string.Empty, StringComparison.Ordinal);
                if (!string.IsNullOrEmpty(text))
                {
                    textArea.Selection.ReplaceSelectionWithText(text);
                }

                textArea.Caret.BringCaretToView();
            }
            catch (OutOfMemoryException) { } // May happen when pasting huge text
            finally
            {
                textArea.Document.EndUpdate();
            }
        }
        catch (Exception ex)
        {
            Log.ForContext<ChatTextEditor>().Information(ex, "Failed to paste");
        }
    }

    private static void HandleTextEditorKeyDownClipboard(object? sender, KeyEventArgs e)
    {
        if (sender is not TextEditor textEditor) return;

        switch (e.Key)
        {
            case Key.V when e.KeyModifiers.HasApplicationShortcutModifier() && textEditor.CanPaste:
            {
                textEditor.Paste();
                e.Handled = true;
                break;
            }
            case Key.C when e.KeyModifiers.HasApplicationShortcutModifier() && textEditor.CanCopy:
            {
                textEditor.Copy();
                e.Handled = true;
                break;
            }
            case Key.X when e.KeyModifiers.HasApplicationShortcutModifier() && textEditor.CanCut:
            {
                textEditor.Cut();
                e.Handled = true;
                break;
            }
        }
    }

    private string? CreateDocumentText(string? text) => LeadingContent is null ? text : string.Concat(ObjectReplacementCharacter.ToString(), text);

    private static string? RemoveLeadingObjectCharacter(string? text) =>
        text is { Length: > 0 } && text[0] == ObjectReplacementCharacter ? text[1..] : text;

    // AvaloniaEdit does not support preedit, so this is a workaround for it.
    // I use harmony to patch TextAreaTextInputMethodClient, and raise PreeditChangedEvent when the preedit text changes.
    // Then I handle this event in ChatTextEditor and update the PreeditText and PreeditRect properties accordingly.
    // https://github.com/AvaloniaUI/AvaloniaEdit/pull/532

    #region Preedit

    public static readonly DirectProperty<ChatTextEditor, string?> PreeditTextProperty = AvaloniaProperty.RegisterDirect<ChatTextEditor, string?>(
        nameof(PreeditText),
        o => o.PreeditText);

    public static readonly DirectProperty<ChatTextEditor, Rect> PreeditRectProperty = AvaloniaProperty.RegisterDirect<ChatTextEditor, Rect>(
        nameof(PreeditRect),
        o => o.PreeditRect);

    public string? PreeditText
    {
        get;
        private set => SetAndRaise(PreeditTextProperty, ref field, value);
    }

    public Rect PreeditRect
    {
        get;
        private set => SetAndRaise(PreeditRectProperty, ref field, value);
    }

    private void HandlePreeditChanged(object? sender, PreeditChangedEventArgs e)
    {
        PreeditText = e.PreeditText;
        PreeditRect = e.CursorRectangle;
        UpdateIsComposing();
        RefreshTextViewVisuals();
    }

    #endregion

    private sealed class ChatTextCompositionSession(ChatTextEditor owner) : IChatTextCompositionSession
    {
        private int _anchorOffset;
        private int _selectionLength;
        private bool _isSelectionConsumed;
        private bool _wasReadOnlyBeforeComposition;
        private string? _previewText;
        private bool _isDisposed;
        private bool _isAttachedToEditor;

        public string? PreviewText
        {
            get => _previewText;
            set
            {
                Dispatcher.UIThread.VerifyAccess();
                ObjectDisposedException.ThrowIf(_isDisposed, this);
                if (string.Equals(_previewText, value, StringComparison.Ordinal)) return;

                _previewText = value;
                owner.RefreshTextViewVisuals();
            }
        }

        public void Commit(string text)
        {
            Dispatcher.UIThread.VerifyAccess();
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            ArgumentNullException.ThrowIfNull(text);

            var trimmed = text.Trim();
            if (trimmed.Length == 0)
            {
                _previewText = null;
                owner.RefreshTextViewVisuals();
                return;
            }

            if (owner._textEditor is not { Document: { } document } textEditor)
            {
                _previewText = null;
                return;
            }

            var minOffset = owner.GetMinimumEditableOffset(document);
            var offset = Math.Clamp(_anchorOffset, minOffset, document.TextLength);
            var replacementLength = _isSelectionConsumed
                ? 0
                : Math.Clamp(_selectionLength, 0, document.TextLength - offset);
            var insertText = PrepareCommittedText(document, offset, replacementLength, trimmed);

            document.BeginUpdate();
            try
            {
                if (replacementLength > 0)
                {
                    document.Remove(offset, replacementLength);
                }

                document.Insert(offset, insertText);
            }
            finally
            {
                document.EndUpdate();
            }

            _anchorOffset = offset + insertText.Length;
            _selectionLength = 0;
            _isSelectionConsumed = true;
            _previewText = null;
            textEditor.Select(_anchorOffset, 0);
            textEditor.TextArea.Caret.BringCaretToView();
            owner.RefreshTextViewVisuals();
        }

        public void Reset()
        {
            Dispatcher.UIThread.VerifyAccess();
            ObjectDisposedException.ThrowIf(_isDisposed, this);

            _previewText = null;
            _selectionLength = 0;
            _isSelectionConsumed = true;
            owner.RefreshTextViewVisuals();
        }

        public void Dispose()
        {
            Dispatcher.UIThread.VerifyAccess();
            if (_isDisposed) return;

            _isDisposed = true;
            _previewText = null;
            if (ReferenceEquals(owner._activeComposition, this))
            {
                owner._activeComposition = null;
            }

            if (_isAttachedToEditor && owner._textEditor is { } textEditor)
            {
                textEditor.IsReadOnly = _wasReadOnlyBeforeComposition;
            }

            owner.UpdateIsComposing();
            owner.RefreshTextViewVisuals();
        }

        internal void AttachToEditor(TextEditor? textEditor)
        {
            if (_isDisposed || textEditor is not { Document: { } document }) return;

            if (!_isAttachedToEditor)
            {
                _isAttachedToEditor = true;
                var minOffset = owner.GetMinimumEditableOffset(document);
                _anchorOffset = Math.Clamp(textEditor.SelectionStart, minOffset, document.TextLength);
                _selectionLength = Math.Clamp(textEditor.SelectionLength, 0, document.TextLength - _anchorOffset);
                _wasReadOnlyBeforeComposition = textEditor.IsReadOnly;
            }

            textEditor.IsReadOnly = true;
        }

        internal bool TryGetPreview(out int offset, [NotNullWhen(true)] out string? previewText)
        {
            if (_isDisposed || string.IsNullOrWhiteSpace(_previewText) || owner._textEditor?.Document is not { } document)
            {
                offset = 0;
                previewText = null;
                return false;
            }

            var minOffset = owner.GetMinimumEditableOffset(document);
            offset = Math.Clamp(_anchorOffset, minOffset, document.TextLength);
            previewText = _previewText;
            return true;
        }

        private static string PrepareCommittedText(TextDocument document, int offset, int replacementLength, string text)
        {
            var needsLeadingSpace =
                offset > 0 &&
                document.GetCharAt(offset - 1) is var previous &&
                previous != ObjectReplacementCharacter &&
                !char.IsWhiteSpace(previous) &&
                !char.IsPunctuation(text[0]);
            var afterOffset = offset + replacementLength;
            var needsTrailingSpace =
                afterOffset < document.TextLength &&
                !char.IsWhiteSpace(document.GetCharAt(afterOffset)) &&
                !char.IsPunctuation(text[^1]);

            return $"{(needsLeadingSpace ? " " : string.Empty)}{text}{(needsTrailingSpace ? " " : string.Empty)}";
        }
    }
}

/// <summary>
/// A visual line element generator that creates a visual line element for the leading inline object.
/// </summary>
/// <param name="chatTextEditor"></param>
/// <param name="textEditor"></param>
public class LeadingContentElementGenerator(ChatTextEditor chatTextEditor, TextEditor textEditor) : VisualLineElementGenerator
{
    public override int GetFirstInterestedOffset(int startOffset)
    {
        if (startOffset > 0) return -1;
        if (chatTextEditor.LeadingContent == null) return -1;
        var document = textEditor.Document;
        if (document is { TextLength: > 0 } && document.GetCharAt(0) == ChatTextEditor.ObjectReplacementCharacter) return 0;
        return -1;
    }

    public override VisualLineElement? ConstructElement(int offset)
    {
        if (offset != 0 || chatTextEditor.LeadingContent == null) return null;
        var document = textEditor.Document;
        if (document == null || document.TextLength == 0 || document.GetCharAt(0) != ChatTextEditor.ObjectReplacementCharacter) return null;

        var contentControl = new ContentControl
        {
            Content = chatTextEditor.LeadingContent,
            ContentTemplate = chatTextEditor.LeadingContentTemplate,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0) // Add some spacing between the leading content and the text
        };

        return new CenteredInlineObjectElement(1, contentControl);
    }
}

/// <summary>
/// A visual line element that represents an inline object and is vertically centered relative to the text baseline.
/// </summary>
/// <param name="documentLength"></param>
/// <param name="element"></param>
public class CenteredInlineObjectElement(int documentLength, Control element) : InlineObjectElement(documentLength, element)
{
    public override TextRun CreateTextRun(int startVisualColumn, ITextRunConstructionContext context)
    {
        return new CenteredInlineObjectRun(1, TextRunProperties, Element);
    }
}

/// <summary>
/// A text run that represents an inline object and is vertically centered relative to the text baseline.
/// </summary>
/// <param name="length"></param>
/// <param name="properties"></param>
/// <param name="element"></param>
public class CenteredInlineObjectRun(int length, TextRunProperties? properties, Control element) : InlineObjectRun(length, properties, element)
{
    public override double Baseline
    {
        get
        {
            var defaultBaseline = base.Baseline;
            if (!double.IsNaN(defaultBaseline) && Math.Abs(TextBlock.GetBaselineOffset(Element) - defaultBaseline) > 0.1)
            {
                return defaultBaseline; // Use explicit baseline if defined
            }

            var controlHeight = Size.Height;
            var fontSize = Properties?.FontRenderingEmSize ?? 14.0;
            // Center the control over the text baseline
            return controlHeight / 2 + (fontSize * 0.3);
        }
    }
}

/// <summary>
/// A background renderer that draws the placeholder text when the editor is empty.
/// </summary>
/// <param name="chatTextEditor"></param>
/// <param name="textEditor"></param>
public class PlaceholderTextRenderer(ChatTextEditor chatTextEditor, TextEditor textEditor) : IBackgroundRenderer
{
    public KnownLayer Layer => KnownLayer.Background;

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (GetLayout(chatTextEditor, textEditor, chatTextEditor.PlaceholderText) is not { } layout) return;

        using var _ = drawingContext.PushOpacity(0.5);
        drawingContext.DrawText(layout.Text, layout.Origin);
    }

    public static (FormattedText Text, Point Origin)? GetLayout(ChatTextEditor chatTextEditor, TextEditor textEditor, string? placeholderText)
    {
        var view = textEditor.TextArea.TextView;
        var document = view.Document;
        if (string.IsNullOrEmpty(placeholderText) || document is null || !chatTextEditor.IsVisuallyEmpty()) return null;

        var typeface = new Typeface(textEditor.FontFamily, textEditor.FontStyle, textEditor.FontWeight, textEditor.FontStretch);
        var text = new FormattedText(
            placeholderText,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            textEditor.FontSize,
            textEditor.Foreground);
        var line = view.GetOrConstructVisualLine(document.GetLineByNumber(1));
        var origin = line.GetVisualPosition(document.TextLength, VisualYPosition.TextTop);
        return (text, origin);
    }
}

/// <summary>
/// A visual line element generator that creates a visual line element for the inline composition preview text.
/// </summary>
/// <param name="chatTextEditor"></param>
public class CompositionElementGenerator(ChatTextEditor chatTextEditor) : VisualLineElementGenerator
{
    public override int GetFirstInterestedOffset(int startOffset)
    {
        if (!chatTextEditor.TryGetCompositionPreview(out var offset, out _)) return -1;
        return offset >= startOffset ? offset : -1;
    }

    public override VisualLineElement? ConstructElement(int offset)
    {
        if (!chatTextEditor.TryGetCompositionPreview(out var anchorOffset, out var previewText) || anchorOffset != offset)
        {
            return null;
        }

        var sanitized = previewText.Replace('\r', ' ').Replace('\n', ' ');
        return string.IsNullOrEmpty(sanitized) ? null : new CompositionVisualLineElement(sanitized);
    }
}

/// <summary>
/// A visual line element that represents the inline composition preview text. It is rendered with an underline and a semi-transparent foreground color.
/// </summary>
/// <param name="text"></param>
public class CompositionVisualLineElement(string text) : VisualLineElement(text.Length, 0)
{
    public override bool CanSplit => text.Length > 1;

    public override TextRun CreateTextRun(int startVisualColumn, ITextRunConstructionContext context)
    {
        var relativeOffset = startVisualColumn - VisualColumn;
        var properties = TextRunProperties.Clone();
        properties.SetTextDecorations(TextDecorations.Underline);
        if (properties.ForegroundBrush is ISolidColorBrush solid)
        {
            properties.SetForegroundBrush(new SolidColorBrush(solid.Color, solid.Opacity * 0.65));
        }

        return new TextCharacters(text.AsMemory(relativeOffset), properties);
    }

    public override void Split(int splitVisualColumn, IList<VisualLineElement> elements, int elementIndex)
    {
        if (splitVisualColumn <= VisualColumn || splitVisualColumn >= VisualColumn + VisualLength)
        {
            throw new ArgumentOutOfRangeException(nameof(splitVisualColumn));
        }

        var splitIndex = splitVisualColumn - VisualColumn;
        var first = new CompositionVisualLineElement(text[..splitIndex]);
        var second = new CompositionVisualLineElement(text[splitIndex..]);
        SplitHelper(first, second, splitVisualColumn, RelativeTextOffset);
        elements[elementIndex] = first;
        elements.Insert(elementIndex + 1, second);
    }
}
