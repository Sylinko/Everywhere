using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Interop;
using Everywhere.Utilities;

namespace Everywhere.Views;

[TemplatePart("PART_ChatTextEditor", typeof(ChatTextEditor), IsRequired = true)]
[TemplatePart("PART_ChatAttachmentItemsControl", typeof(ChatAttachmentItemsControl), IsRequired = true)]
[TemplatePart("PART_AttachmentScrollViewer", typeof(ScrollViewer), IsRequired = true)]
[TemplatePart("PART_ResizeThumb", typeof(Thumb))]
public sealed class ChatInputArea : TemplatedControl
{
    public static readonly StyledProperty<ChatSendKeyMode> SendKeyModeProperty =
        AvaloniaProperty.Register<ChatInputArea, ChatSendKeyMode>(nameof(SendKeyMode));

    public static readonly DirectProperty<ChatInputArea, KeyboardShortcut> SendShortcutProperty =
        AvaloniaProperty.RegisterDirect<ChatInputArea, KeyboardShortcut>(
            nameof(SendShortcut),
            o => o.SendShortcut);

    public static readonly DirectProperty<ChatInputArea, KeyboardShortcut> NewLineShortcutProperty =
        AvaloniaProperty.RegisterDirect<ChatInputArea, KeyboardShortcut>(
            nameof(NewLineShortcut),
            o => o.NewLineShortcut);

    public static readonly DirectProperty<ChatInputArea, KeyboardShortcut> OppositeModeShortcutProperty =
        AvaloniaProperty.RegisterDirect<ChatInputArea, KeyboardShortcut>(
            nameof(OppositeModeShortcut),
            o => o.OppositeModeShortcut);

    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<ChatInputArea, string?>(nameof(Text));

    public static readonly StyledProperty<int> MaxLengthProperty =
        ChatTextEditor.MaxLengthProperty.AddOwner<ChatInputArea>();

    public static readonly StyledProperty<string?> PlaceholderTextProperty =
        ChatTextEditor.PlaceholderTextProperty.AddOwner<ChatInputArea>();

    public static readonly StyledProperty<CustomAssistant?> SelectedCustomAssistantProperty =
        AvaloniaProperty.Register<ChatInputArea, CustomAssistant?>(nameof(SelectedCustomAssistant));

    public static readonly StyledProperty<IReadOnlyList<CustomAssistant>?> CustomAssistantItemsSourceProperty =
        AvaloniaProperty.Register<ChatInputArea, IReadOnlyList<CustomAssistant>?>(nameof(CustomAssistantItemsSource));

    public static readonly StyledProperty<object?> ToolBarContentProperty =
        AvaloniaProperty.Register<ChatInputArea, object?>(nameof(ToolBarContent));

    public static readonly StyledProperty<object?> TrailingContentProperty =
        AvaloniaProperty.Register<ChatInputArea, object?>(nameof(TrailingContent));

    public static readonly StyledProperty<IRelayCommand<string>?> CommandProperty =
        AvaloniaProperty.Register<ChatInputArea, IRelayCommand<string>?>(nameof(Command));

    public static readonly StyledProperty<IRelayCommand<string>?> AlternateCommandProperty =
        AvaloniaProperty.Register<ChatInputArea, IRelayCommand<string>?>(nameof(AlternateCommand));

    public static readonly StyledProperty<ICollection<ChatAttachment>?> ChatAttachmentItemsSourceProperty =
        AvaloniaProperty.Register<ChatInputArea, ICollection<ChatAttachment>?>(nameof(ChatAttachmentItemsSource));

    public static readonly StyledProperty<IRelayCommand<ChatAttachment>?> RemoveAttachmentCommandProperty =
        AvaloniaProperty.Register<ChatInputArea, IRelayCommand<ChatAttachment>?>(nameof(RemoveAttachmentCommand));

    public static readonly StyledProperty<object?> LeadingContentProperty =
        ChatTextEditor.LeadingContentProperty.AddOwner<ChatInputArea>();

    public static readonly StyledProperty<IDataTemplate?> LeadingContentTemplateProperty =
        ChatTextEditor.LeadingContentTemplateProperty.AddOwner<ChatInputArea>();

    public static readonly StyledProperty<bool> IsHeightResizableProperty =
        AvaloniaProperty.Register<ChatInputArea, bool>(nameof(IsHeightResizable));

    public static readonly StyledProperty<double?> PreferredEditorHeightProperty =
        ChatTextEditor.PreferredEditorHeightProperty.AddOwner<ChatInputArea>();

    public static readonly StyledProperty<double> MaxEditorHeightProperty =
        ChatTextEditor.MaxEditorHeightProperty.AddOwner<ChatInputArea>();

    public ChatSendKeyMode SendKeyMode
    {
        get => GetValue(SendKeyModeProperty);
        set => SetValue(SendKeyModeProperty, value);
    }

    public KeyboardShortcut SendShortcut
    {
        get;
        private set => SetAndRaise(SendShortcutProperty, ref field, value);
    } = ChatSendKeyMode.Enter.GetSendShortcut();

    public KeyboardShortcut NewLineShortcut
    {
        get;
        private set => SetAndRaise(NewLineShortcutProperty, ref field, value);
    } = ChatSendKeyMode.Enter.GetNewLineShortcut();

    public KeyboardShortcut OppositeModeShortcut
    {
        get;
        private set => SetAndRaise(OppositeModeShortcutProperty, ref field, value);
    } = ChatSendKeyMode.Enter.GetOppositeModeShortcut();

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public string SelectedText
    {
        set => _chatTextEditor?.SelectedText = value;
    }

    public int MaxLength
    {
        get => GetValue(MaxLengthProperty);
        set => SetValue(MaxLengthProperty, value);
    }

    public string? PlaceholderText
    {
        get => GetValue(PlaceholderTextProperty);
        set => SetValue(PlaceholderTextProperty, value);
    }

    public CustomAssistant? SelectedCustomAssistant
    {
        get => GetValue(SelectedCustomAssistantProperty);
        set => SetValue(SelectedCustomAssistantProperty, value);
    }

    public IReadOnlyList<CustomAssistant>? CustomAssistantItemsSource
    {
        get => GetValue(CustomAssistantItemsSourceProperty);
        set => SetValue(CustomAssistantItemsSourceProperty, value);
    }

    public object? ToolBarContent
    {
        get => GetValue(ToolBarContentProperty);
        set => SetValue(ToolBarContentProperty, value);
    }

    public object? TrailingContent
    {
        get => GetValue(TrailingContentProperty);
        set => SetValue(TrailingContentProperty, value);
    }

    /// <summary>
    /// When the text is executed, the text will be passed as the parameter.
    /// </summary>
    public IRelayCommand<string>? Command
    {
        get => GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    public IRelayCommand<string>? AlternateCommand
    {
        get => GetValue(AlternateCommandProperty);
        set => SetValue(AlternateCommandProperty, value);
    }

    public ICollection<ChatAttachment>? ChatAttachmentItemsSource
    {
        get => GetValue(ChatAttachmentItemsSourceProperty);
        set => SetValue(ChatAttachmentItemsSourceProperty, value);
    }

    public IRelayCommand<ChatAttachment>? RemoveAttachmentCommand
    {
        get => GetValue(RemoveAttachmentCommandProperty);
        set => SetValue(RemoveAttachmentCommandProperty, value);
    }

    public object? LeadingContent
    {
        get => GetValue(LeadingContentProperty);
        set => SetValue(LeadingContentProperty, value);
    }

    public IDataTemplate? LeadingContentTemplate
    {
        get => GetValue(LeadingContentTemplateProperty);
        set => SetValue(LeadingContentTemplateProperty, value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether the user can drag the top handle to resize the editor height.
    /// </summary>
    public bool IsHeightResizable
    {
        get => GetValue(IsHeightResizableProperty);
        set => SetValue(IsHeightResizableProperty, value);
    }

    /// <summary>
    /// Gets or sets the preferred minimum height of the inner text editor in device-independent pixels.
    /// When below the automatic growth limit, the editor still grows with content up to <see cref="ChatTextEditor.DefaultMaxAutoGrowLines"/>.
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

    /// <summary>
    /// Gets the input editor from the current template, or null before the template is applied.
    /// </summary>
    public ChatTextEditor? TextEditor => _chatTextEditor;

    internal double MinEditorHeight => _chatTextEditor?.MinEditorHeight ?? 21d;

    internal double ActualEditorHeight => _chatTextEditor?.ActualEditorHeight ?? 0d;

    internal bool IsInputIdle =>
        string.IsNullOrEmpty(Text) &&
        _chatTextEditor?.IsVisuallyEmpty() is not false &&
        _chatTextEditor?.IsComposing is not true &&
        (ChatAttachmentItemsSource?.Count ?? 0) == 0;

    private const double AutoResetSnapTolerance = 4d;
    private const double ResizeDragThreshold = 3d;

    private ChatTextEditor? _chatTextEditor;
    private Thumb? _resizeThumb;
    private Visual? _dragCoordinateRoot;
    private double _dragStartPointerY;
    private double _dragStartEditorHeight;
    private bool _isResizing;
    private bool _hasExceededDragThreshold;
    private IDisposable? _attachmentScrollViewerPointerWheelChangedSubscription;
    private IDisposable? _attachmentScrollViewerPointerPressedSubscription;
    private ChatAttachmentItemsControl? _chatAttachmentItemsControl;

    public long AttachmentInteractionVersion { get; private set; }

    public ChatInputArea()
    {
        AddHandler(KeyDownEvent, HandleKeyDown, RoutingStrategies.Tunnel);
    }

    public bool TryGetAttachmentBoundsOnScreen(VisualElementAttachment attachment, out PixelRect bounds)
    {
        bounds = default;
        return _chatAttachmentItemsControl?.TryGetAttachmentBoundsOnScreen(attachment, out bounds) ?? false;
    }

    public bool RegisterPendingAttachment(VisualElementAttachment attachment)
    {
        if (_chatAttachmentItemsControl is null) ApplyTemplate();
        if (_chatAttachmentItemsControl is not { } control) return false;

        control.RegisterPendingAttachment(attachment);
        return true;
    }

    public bool BeginAttachmentAcceptance(VisualElementAttachment attachment)
    {
        return _chatAttachmentItemsControl?.BeginAttachmentAcceptance(attachment) ?? false;
    }

    public bool IsAttachmentReady(VisualElementAttachment attachment, out PixelRect bounds)
    {
        bounds = default;
        return _chatAttachmentItemsControl?.IsAttachmentReady(attachment, out bounds) ?? false;
    }

    public void CompleteAttachmentAcceptance(VisualElementAttachment attachment)
    {
        _chatAttachmentItemsControl?.CompleteAttachmentAcceptance(attachment);
    }

    public void CancelAttachmentAcceptance(VisualElementAttachment attachment)
    {
        _chatAttachmentItemsControl?.CancelAttachmentAcceptance(attachment);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);

        DisposeHelper.DisposeToDefault(ref _attachmentScrollViewerPointerWheelChangedSubscription);
        DisposeHelper.DisposeToDefault(ref _attachmentScrollViewerPointerPressedSubscription);
        DetachResizeThumb();

        _chatTextEditor = e.NameScope.Find<ChatTextEditor>("PART_ChatTextEditor").NotNull();
        _chatAttachmentItemsControl = e.NameScope.Find<ChatAttachmentItemsControl>("PART_ChatAttachmentItemsControl").NotNull();
        var attachmentScrollViewer = e.NameScope.Find<ScrollViewer>("PART_AttachmentScrollViewer").NotNull();
        _resizeThumb = e.NameScope.Find<Thumb>("PART_ResizeThumb");
        if (_resizeThumb is not null)
        {
            // Handle press in Tunnel so double-click resets height before Thumb captures the pointer or enters :pressed.
            _resizeThumb.AddHandler(PointerPressedEvent, HandleResizeThumbPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            _resizeThumb.AddHandler(PointerMovedEvent, HandleResizeThumbPointerMoved, RoutingStrategies.Bubble, handledEventsToo: true);
            _resizeThumb.AddHandler(PointerReleasedEvent, HandleResizeThumbPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
            _resizeThumb.PointerCaptureLost += HandleResizeThumbPointerCaptureLost;
        }
        _attachmentScrollViewerPointerWheelChangedSubscription = attachmentScrollViewer.AddDisposableHandler(
            PointerWheelChangedEvent,
            (_, _) => AttachmentInteractionVersion++,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        _attachmentScrollViewerPointerPressedSubscription = attachmentScrollViewer.AddDisposableHandler(
            PointerPressedEvent,
            (_, args) =>
            {
                if (args.Source is Visual source &&
                    (source is ScrollBar || source.GetVisualAncestors().OfType<ScrollBar>().Any()))
                {
                    AttachmentInteractionVersion++;
                }
            },
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelResize();
        base.OnDetachedFromVisualTree(e);
    }

    public void Focus() => _chatTextEditor?.Focus();

    internal bool TryDismissInputSuggestion() => _chatTextEditor?.TryDismissFocusedSuggestion() == true;

    private void DetachResizeThumb()
    {
        CancelResize();
        if (_resizeThumb is null)
        {
            return;
        }

        _resizeThumb.RemoveHandler(PointerPressedEvent, HandleResizeThumbPointerPressed);
        _resizeThumb.RemoveHandler(PointerMovedEvent, HandleResizeThumbPointerMoved);
        _resizeThumb.RemoveHandler(PointerReleasedEvent, HandleResizeThumbPointerReleased);
        _resizeThumb.PointerCaptureLost -= HandleResizeThumbPointerCaptureLost;
        _resizeThumb = null;
    }

    private void CancelResize()
    {
        _isResizing = false;
        _hasExceededDragThreshold = false;
        _dragCoordinateRoot = null;
    }

    private void HandleResizeThumbPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsHeightResizable ||
            _chatTextEditor is null ||
            _resizeThumb is null ||
            e.GetCurrentPoint(_resizeThumb).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
        {
            return;
        }

        if (e.ClickCount >= 2)
        {
            CancelResize();
            _chatTextEditor.TemporaryMaxEditorHeight = null;
            SetCurrentValue(PreferredEditorHeightProperty, null);
            e.Handled = true;
            return;
        }

        var coordinateRoot = TopLevel.GetTopLevel(this);
        if (coordinateRoot is null)
        {
            return;
        }

        var minHeight = _chatTextEditor.MinEditorHeight;
        var effectiveMax = _chatTextEditor.GetEffectiveMaxEditorHeight();

        _dragCoordinateRoot = coordinateRoot;
        _dragStartPointerY = e.GetPosition(coordinateRoot).Y;
        _dragStartEditorHeight = Math.Clamp(_chatTextEditor.ActualEditorHeight, minHeight, effectiveMax);
        _hasExceededDragThreshold = false;
        _isResizing = true;
    }

    private void HandleResizeThumbPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isResizing || _chatTextEditor is null || _dragCoordinateRoot is null)
        {
            return;
        }

        // Measure displacement relative to a stable ancestor because this bottom-docked panel moves the thumb as it grows.
        var deltaY = _dragStartPointerY - e.GetPosition(_dragCoordinateRoot).Y;
        if (!_hasExceededDragThreshold)
        {
            if (Math.Abs(deltaY) < ResizeDragThreshold)
            {
                return;
            }

            _hasExceededDragThreshold = true;
        }

        var minHeight = _chatTextEditor.MinEditorHeight;
        var effectiveMax = _chatTextEditor.GetEffectiveMaxEditorHeight();
        var autoGrowCap = Math.Min(minHeight * ChatTextEditor.DefaultMaxAutoGrowLines, effectiveMax);
        var desiredHeight = Math.Clamp(_dragStartEditorHeight + deltaY, minHeight, effectiveMax);
        var naturalAutoHeight = Math.Clamp(_chatTextEditor.GetNaturalContentHeight(), minHeight, autoGrowCap);

        if (desiredHeight <= minHeight + AutoResetSnapTolerance)
        {
            SetCurrentValue(PreferredEditorHeightProperty, null);
            _chatTextEditor.TemporaryMaxEditorHeight = naturalAutoHeight > minHeight + AutoResetSnapTolerance ? minHeight : null;
            return;
        }

        if (desiredHeight < naturalAutoHeight - 0.5d)
        {
            // Dragging below current natural auto-grown height compresses the editor temporarily
            // without raising the persisted minimum height baseline.
            _chatTextEditor.TemporaryMaxEditorHeight = desiredHeight;
            if (PreferredEditorHeight is { } currentPreferred &&
                double.IsFinite(currentPreferred) &&
                currentPreferred > desiredHeight)
            {
                SetCurrentValue(PreferredEditorHeightProperty, desiredHeight);
            }

            return;
        }

        if (_chatTextEditor.TemporaryMaxEditorHeight is not null &&
            desiredHeight <= naturalAutoHeight + AutoResetSnapTolerance)
        {
            // Dragging back up from a temporary cap to the natural auto-grown height restores auto mode
            // without unexpectedly persisting a taller baseline.
            _chatTextEditor.TemporaryMaxEditorHeight = null;
            return;
        }

        _chatTextEditor.TemporaryMaxEditorHeight = null;
        SetCurrentValue(PreferredEditorHeightProperty, desiredHeight);
    }

    private void HandleResizeThumbPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        CancelResize();
    }

    private void HandleResizeThumbPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        CancelResize();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SendKeyModeProperty)
        {
            var mode = change.GetNewValue<ChatSendKeyMode>();
            SendShortcut = mode.GetSendShortcut();
            NewLineShortcut = mode.GetNewLineShortcut();
            OppositeModeShortcut = mode.GetOppositeModeShortcut();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        // Because this control is inherited from TextBox, it will receive pointer events and broke the MenuItem's pointer events.
        // We need to ignore pointer events if the source is a StyledElement that is inside a MenuItem.
        if (e.Source is StyledElement element && element.FindLogicalAncestorOfType<MenuItem>() != null)
        {
            return;
        }

        base.OnPointerPressed(e);
    }

    private void HandleKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers.IsApplicationShortcutModifierOnly())
        {
            var index = e.Key switch
            {
                >= Key.D1 and <= Key.D9 => e.Key - Key.D1,
                Key.D0 => 9,
                _ => -1
            };

            if (index >= 0 && CustomAssistantItemsSource is { } assistants && index < assistants.Count)
            {
                SelectedCustomAssistant = assistants[index];
                e.Handled = true;
                return;
            }

            if (e.Key == Key.V)
            {
                var pastingEvent = new RoutedEventArgs(TextBox.PastingFromClipboardEvent, this);
                RaiseEvent(pastingEvent);
                e.Handled = pastingEvent.Handled;
            }
        }

        switch (e.Key)
        {
            case Key.Enter:
            {
                HandleEnterKeyDown(e);
                break;
            }
        }
    }

    private void HandleEnterKeyDown(KeyEventArgs e)
    {
        var isCtrlEnterSend = SendKeyMode == ChatSendKeyMode.CtrlEnter;
        var isSend = isCtrlEnterSend
            ? e.KeyModifiers.IsApplicationShortcutModifierOnly()
            : e.KeyModifiers == KeyModifiers.None;
        if (isSend)
        {
            if (Command?.CanExecute(Text) is true)
            {
                Command.Execute(Text);
                e.Handled = true;
            }

            return;
        }

        var isOpposite = isCtrlEnterSend
            ? e.KeyModifiers.IsApplicationShortcutModifierOnly(KeyModifiers.Shift)
            : e.KeyModifiers.IsApplicationShortcutModifierOnly();
        if (isOpposite && AlternateCommand?.CanExecute(Text) is true)
        {
            AlternateCommand.Execute(Text);
            e.Handled = true;
        }
    }
}
