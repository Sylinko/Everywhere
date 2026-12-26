using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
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
using Avalonia.VisualTree;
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
    /// Gets whether exclusive composition or native IME preedit owns input.
    /// A dismissible suggestion does not take ownership.
    /// </summary>
    public bool IsComposing => _isComposing;

    internal int CompositionPreviewOffset => _activeComposition?.PreviewOffset ?? -1;

    /// <summary>
    /// Raised for native preedit updates, including the initial empty update before the
    /// first marked character. Losing keyboard focus is not a new input attempt.
    /// </summary>
    public event EventHandler? PreeditChanged;

    // Source-host tests can opt out of assembly patches. In that case only AvaloniaEdit's
    // native inline cleanup is available; bind the full drawing cleanup once when present.
    private static readonly Action<TextView> ReleaseDisposedLines = typeof(TextView)
        .GetMethod(nameof(ReleaseDisposedLines), BindingFlags.Instance | BindingFlags.NonPublic)
        ?.CreateDelegate<Action<TextView>>() ?? RemoveInlineObjectsNow;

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
        AddHandler(KeyDownEvent, HandleCompositionKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);

        DisposeHelper.DisposeToDefault(ref _textChangedSubscription);

        if (_textEditor != null)
        {
            var oldView = _textEditor.TextArea.TextView;
            oldView.ElementGenerators.Clear();
            if (!DismissSuggestion(ChatTextCompositionEndReason.Detached))
            {
                ReleaseVisualLines(oldView);
            }

            oldView.BackgroundRenderers.Clear();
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

    // Redraw invalidates the lines, but AvaloniaEdit normally keeps the old content until
    // the next measure. Hidden windows and detached templates may never get that pass.
    private static void ReleaseVisualLines(TextView view)
    {
        view.Redraw();
        ReleaseDisposedLines(view);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RemoveInlineObjectsNow")]
    private static extern void RemoveInlineObjectsNow(TextView view);

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DismissSuggestion(ChatTextCompositionEndReason.Detached);
        base.OnDetachedFromVisualTree(e);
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
    /// <remarks>
    /// The parameterless overload must remain available for binary compatibility with existing mods.
    /// </remarks>
    public IChatTextCompositionSession BeginComposition()
    {
        return BeginComposition(new ChatTextCompositionOptions { ShouldFormatDictation = true });
    }

    /// <summary>
    /// Begins a composition at the current caret or selection. Exclusive composition takes
    /// precedence over a dismissible preview, but never displaces another exclusive owner.
    /// </summary>
    /// <exception cref="InvalidOperationException">The editor cannot grant the requested session.</exception>
    public IChatTextCompositionSession BeginComposition(ChatTextCompositionOptions options)
    {
        if (TryBeginComposition(options, out var session))
        {
            return session;
        }

        throw new InvalidOperationException("The editor cannot start the requested composition.");
    }

    /// <summary>
    /// Tries to acquire a composition on the UI thread. A dismissible preview can only start
    /// in a writable editor with no other composition or IME preedit.
    /// </summary>
    public bool TryBeginComposition(ChatTextCompositionOptions options, [NotNullWhen(true)] out IChatTextCompositionSession? session)
    {
        Dispatcher.UIThread.VerifyAccess();
        ArgumentNullException.ThrowIfNull(options);
        var isExclusive = options.Mode == ChatTextCompositionMode.Exclusive;
        var previous = _activeComposition;
        if (previous is { IsExclusive: true } ||
            !isExclusive && (previous is not null || IsComposing || _textEditor is not { IsReadOnly: false }))
        {
            session = null;
            return false;
        }

        // Publish the new owner before notifying the previous one that it has ended.
        var next = new ChatTextCompositionSession(this, options);
        _activeComposition = next;
        session = next;
        next.AttachToEditor(_textEditor);
        if (previous is not null)
        {
            previous.End(ChatTextCompositionEndReason.Superseded);
            return true;
        }

        UpdateIsComposing();
        RefreshTextViewVisuals();
        return true;
    }

    private bool DismissSuggestion(ChatTextCompositionEndReason reason = ChatTextCompositionEndReason.Dismissed)
    {
        if (_activeComposition is not { IsExclusive: false } suggestion)
        {
            return false;
        }

        suggestion.End(reason);
        return true;
    }

    internal bool TryDismissFocusedSuggestion() => HasFocusedPreview() && DismissSuggestion();

    private bool HasFocusedPreview()
    {
        if (_textEditor?.TextArea is not { IsKeyboardFocusWithin: true, TextView: var view } ||
            _activeComposition is not { HasPreview: true } ||
            !view.VisualLinesValid)
        {
            return false;
        }

        // A long line can skip generators entirely, and a link can consume the anchor.
        // Never let invisible suggestions take over Tab or Escape.
        return view.VisualLines.Any(line => line.Elements.Any(element => element is CompositionVisualLineElement));
    }

    private void HandleCompositionKeyDown(object? sender, KeyEventArgs e)
    {
        if (_activeComposition is not { } session || !HasFocusedPreview())
        {
            return;
        }

        if (e is { Key: Key.Escape, KeyModifiers: KeyModifiers.None } && DismissSuggestion())
        {
            e.Handled = true;
            return;
        }

        session.RaiseKeyDown(e);

        // Let the editor navigate or delete real characters, not the preview's virtual columns.
        // A subscriber may already have committed or replaced this session during KeyDown.
        if (e.Handled || session.IsExclusive || !ReferenceEquals(session, _activeComposition))
        {
            return;
        }

        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or
            Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.Delete or Key.Back)
        {
            session.End(ChatTextCompositionEndReason.Dismissed);
        }
    }

    internal bool IsVisuallyEmpty()
    {
        if (_textEditor?.Document is not { } document) return true;
        if (_activeComposition is { HasPreview: true }) return false;
        if (!string.IsNullOrWhiteSpace(PreeditText)) return false;

        for (var i = 0; i < document.TextLength; i++)
        {
            if (document.GetCharAt(i) != ObjectReplacementCharacter) return false;
        }

        return true;
    }

    internal VisualLineElement? CreateCompositionPreview(int offset) => _activeComposition?.CreatePreview(offset);

    private int GetMinimumEditableOffset(TextDocument document) =>
        LeadingContent is not null && document.TextLength > 0 && document.GetCharAt(0) == ObjectReplacementCharacter ? 1 : 0;

    private void RefreshTextViewVisuals()
    {
        if (_textEditor is not { } textEditor) return;

        textEditor.TextArea.TextView.Redraw();
    }

    private void UpdateIsComposing()
    {
        var isComposing = _activeComposition is { IsExclusive: true } || !string.IsNullOrEmpty(PreeditText);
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

    // The AvaloniaEdit patch forwards the native IME's preedit and cursor rectangle
    // to the template popup. See https://github.com/AvaloniaUI/AvaloniaEdit/pull/532.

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

        // Win32 sends null both when composition starts and when the IME loses its client.
        // Only the first should invalidate a suggestion (including one still being computed).
        if (e.PreeditText is not null || _textEditor?.TextArea.IsKeyboardFocusWithin == true)
        {
            DismissSuggestion();
            PreeditChanged?.Invoke(this, EventArgs.Empty);
        }

        RefreshTextViewVisuals();
    }

    #endregion

    private sealed class ChatTextCompositionSession : IChatTextCompositionSession
    {
        public ChatTextCompositionMode Mode => _options.Mode;

        public bool IsExclusive => Mode == ChatTextCompositionMode.Exclusive;

        public string? PreviewText
        {
            get => _runs is [CompositionTextRun run] ? run.Text : null;
            set
            {
                VerifyAccess();
                if (string.IsNullOrEmpty(value))
                {
                    ClearPreview();
                    return;
                }

                if (_runs is [CompositionTextRun { IsPlainPreview: true } run] && run.Text == value)
                {
                    return;
                }

                _runs = [CompositionTextRun.CreatePreview(value)];
                _owner.RefreshTextViewVisuals();
            }
        }

        public bool HasPreview => PreviewText is { } text ? !string.IsNullOrWhiteSpace(text) : _runs.Length > 0;

        public int PreviewOffset
        {
            get
            {
                if (!HasPreview || _owner._textEditor?.Document is not { } document)
                {
                    return -1;
                }

                return Math.Clamp(_anchorOffset, _owner.GetMinimumEditableOffset(document), document.TextLength);
            }
        }

        public event EventHandler<KeyEventArgs>? KeyDown;
        public event EventHandler<ChatTextCompositionEndedEventArgs>? Ended;

        private readonly ChatTextEditor _owner;
        private readonly ChatTextCompositionOptions _options;
        private CompositionRun[] _runs = [];

        // Redraw replaces the requested runs immediately, but the last visual line still
        // owns its controls until measure. Don't extend that line's lifetime from the session.
        private readonly WeakReference<CompositionRun[]> _renderedRuns = new([]);
        private TextEditor? _attachedEditor;
        private int _anchorOffset;
        private int _selectionLength;
        private bool _wasReadOnlyBeforeComposition;
        private bool _isDisposed;

        public ChatTextCompositionSession(ChatTextEditor owner, ChatTextCompositionOptions options)
        {
            _owner = owner;
            _options = options;
        }

        public void RaiseKeyDown(KeyEventArgs e) => KeyDown?.Invoke(this, e);

        public void SetPreview(params ReadOnlySpan<CompositionRun> runs)
        {
            VerifyAccess();
            if (runs.IsEmpty)
            {
                ClearPreview();
                return;
            }

            var controls = default(HashSet<Control>);
            foreach (var run in runs)
            {
                ArgumentNullException.ThrowIfNull(run);
                if (run.VisualLength <= 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(runs), "A preview run must occupy at least one visual column.");
                }

                if (run is not CompositionControlRun { Control: var control })
                {
                    continue;
                }

                controls ??= new HashSet<Control>(ReferenceEqualityComparer.Instance);
                if (!controls.Add(control) || !CanHost(control))
                {
                    throw new ArgumentException("Each preview position requires a distinct, available control.", nameof(runs));
                }
            }

            // Visual lines keep this snapshot until the next layout, including during word wrap.
            _runs = runs.ToArray();
            _owner.RefreshTextViewVisuals();
        }

        private bool CanHost(Control control)
        {
            var visualParent = control.GetVisualParent();
            if (control.Parent is null && visualParent is null)
            {
                return true;
            }

            // Layers can be visual children without a logical parent. Even when both
            // parents match, a leading strategy is not a control owned by this preview.
            return _attachedEditor?.TextArea.TextView is { } view &&
                   ReferenceEquals(visualParent, view) &&
                   ReferenceEquals(control.Parent, view) &&
                   _renderedRuns.TryGetTarget(out var rendered) &&
                   rendered.Any(run => run is CompositionControlRun previous && ReferenceEquals(previous.Control, control));
        }

        private void ClearPreview()
        {
            if (_runs.Length == 0)
            {
                return;
            }

            _runs = [];
            _owner.RefreshTextViewVisuals();
        }

        private void VerifyAccess()
        {
            Dispatcher.UIThread.VerifyAccess();
            ObjectDisposedException.ThrowIf(_isDisposed, this);
        }

        public void Commit(string text)
        {
            VerifyAccess();
            ArgumentNullException.ThrowIfNull(text);

            var textEditor = _attachedEditor;

            // Document.Replace can synchronously notify the producer and make it dispose
            // the session. Reserve the end notification until the edit and caret move finish.
            if (!IsExclusive)
            {
                BeginEnd();
            }

            var reason = ChatTextCompositionEndReason.Dismissed;
            try
            {
                var value = _options.ShouldFormatDictation ? text.Trim() : text;
                if (value.Length == 0 || textEditor?.Document is not { } document)
                {
                    ClearPreview();
                    return;
                }

                var offset = Math.Clamp(_anchorOffset, _owner.GetMinimumEditableOffset(document), document.TextLength);
                var replacementLength = Math.Clamp(_selectionLength, 0, document.TextLength - offset);
                var insertText = _options.ShouldFormatDictation
                    ? PrepareCommittedText(document, offset, replacementLength, value)
                    : value;

                _runs = [];
                document.Replace(offset, replacementLength, insertText);
                reason = ChatTextCompositionEndReason.Committed;
                _anchorOffset = offset + insertText.Length;
                _selectionLength = 0;
                textEditor.Select(_anchorOffset, 0);
                textEditor.TextArea.Caret.BringCaretToView();
            }
            finally
            {
                if (!IsExclusive)
                {
                    FinishEnd(reason);
                }
            }
        }

        public void Reset()
        {
            VerifyAccess();
            ClearPreview();
            _selectionLength = 0;
        }

        public void Dispose() => End(ChatTextCompositionEndReason.Disposed);

        public void End(ChatTextCompositionEndReason reason)
        {
            Dispatcher.UIThread.VerifyAccess();
            if (_isDisposed)
            {
                return;
            }

            BeginEnd();
            FinishEnd(reason);
        }

        private void BeginEnd()
        {
            _isDisposed = true;
            DetachFromEditor();
        }

        private void FinishEnd(ChatTextCompositionEndReason reason)
        {
            if (ReferenceEquals(_owner._activeComposition, this))
            {
                _owner._activeComposition = null;
            }

            _runs = [];
            if (_owner._textEditor is { } editor)
            {
                ReleaseVisualLines(editor.TextArea.TextView);
            }

            _owner.UpdateIsComposing();
            var ended = Ended;
            Ended = null;
            KeyDown = null;
            ended?.Invoke(this, new ChatTextCompositionEndedEventArgs(reason));
        }

        public void AttachToEditor(TextEditor? textEditor)
        {
            if (_isDisposed || textEditor is not { Document: { } document })
            {
                return;
            }

            if (_attachedEditor is null)
            {
                var minOffset = _owner.GetMinimumEditableOffset(document);
                _anchorOffset = Math.Clamp(textEditor.SelectionStart, minOffset, document.TextLength);
                var selectionEnd = textEditor.SelectionStart + textEditor.SelectionLength;
                _selectionLength = Math.Clamp(selectionEnd - _anchorOffset, 0, document.TextLength - _anchorOffset);
            }
            else
            {
                // The template changed. Preserve the original document anchor, not the new caret.
                DetachFromEditor();
            }

            _attachedEditor = textEditor;
            if (IsExclusive)
            {
                _wasReadOnlyBeforeComposition = textEditor.IsReadOnly;
                textEditor.IsReadOnly = true;
                return;
            }

            // The anchor is a document offset, not a moving marker. A changed selection or a
            // programmatic edit (including paste, drop and undo) invalidates it just like typing.
            textEditor.TextChanged += HandleInputChanged;
            textEditor.TextArea.SelectionChanged += HandleInputChanged;
            textEditor.TextArea.Caret.PositionChanged += HandleInputChanged;
        }

        private void DetachFromEditor()
        {
            if (_attachedEditor is not { } textEditor)
            {
                return;
            }

            _attachedEditor = null;
            if (IsExclusive)
            {
                textEditor.IsReadOnly = _wasReadOnlyBeforeComposition;
                return;
            }

            textEditor.TextChanged -= HandleInputChanged;
            textEditor.TextArea.SelectionChanged -= HandleInputChanged;
            textEditor.TextArea.Caret.PositionChanged -= HandleInputChanged;
        }

        private void HandleInputChanged(object? sender, EventArgs e)
        {
            End(ChatTextCompositionEndReason.Dismissed);
        }

        public CompositionVisualLineElement? CreatePreview(int offset)
        {
            if (offset != PreviewOffset)
            {
                return null;
            }

            _renderedRuns.SetTarget(_runs);
            return new CompositionVisualLineElement(_runs);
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
public class CenteredInlineObjectRun(int length, TextRunProperties properties, Control element)
    : InlineObjectRun(length, properties, element), IInlineObjectLayout
{
    /// <inheritdoc />
    public bool IsCentered => !Element.IsSet(TextBlock.BaselineOffsetProperty);

    /// <inheritdoc />
    public override Size Size
    {
        get
        {
            var size = base.Size;
            if (!IsCentered)
            {
                return size;
            }

            // A control that fits the editor's normal row must not add extra descent to a
            // fallback font's ascent. Arrange still uses the full desired size, not this height.
            var height = size.Height;
            if (height > _metrics.LineHeight && FitsDefaultRow(height))
            {
                height = _metrics.LineHeight;
            }

            // The formatter adds the line gap once after combining all runs.
            return new Size(size.Width, Math.Max(0, height - _metrics.LineGap));
        }
    }

    /// <inheritdoc />
    public override double Baseline
    {
        get
        {
            if (!IsCentered)
            {
                return base.Baseline;
            }

            // Give the control the same center-to-baseline distance as the surrounding text.
            return _metrics.Baseline + (Size.Height - _metrics.LineHeight) / 2;
        }
    }

    private readonly TextMetrics _metrics = new(properties.Typeface.GlyphTypeface, properties.FontRenderingEmSize);

    private bool FitsDefaultRow(double height)
    {
        if (Element.Parent is not TextView view)
        {
            return false;
        }

        var lineHeight = view.UseLayoutRounding
            ? LayoutHelper.RoundLayoutValueUp(view.DefaultLineHeight, LayoutHelper.GetLayoutScale(view))
            : view.DefaultLineHeight;
        return height <= lineHeight;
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
        var baseline = line.GetVisualPosition(document.TextLength, VisualYPosition.Baseline);
        return (text, new Point(baseline.X, baseline.Y - text.Baseline));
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
        var offset = chatTextEditor.CompositionPreviewOffset;
        return offset >= startOffset ? offset : -1;
    }

    public override VisualLineElement? ConstructElement(int offset) => chatTextEditor.CreateCompositionPreview(offset);
}
