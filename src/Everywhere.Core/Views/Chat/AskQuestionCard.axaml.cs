using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Interop;
using ShadUI;

namespace Everywhere.Views;

[TemplatePart("PART_Expander", typeof(Expander))]
[TemplatePart("PART_QuestionContent", typeof(ConditionalContentControl))]
public partial class AskQuestionCard : Card
{
    public sealed partial class OptionWrapper(ChatPluginQuestionOption option) : ObservableObject
    {
        public ChatPluginQuestionOption Option { get; } = option;

        [ObservableProperty]
        public partial bool IsSelected { get; set; }

        [RelayCommand]
        private void Select() => IsSelected = true;
    }

    public sealed partial class QuestionWrapper : ObservableObject
    {
        public ChatPluginQuestion Question { get; }
        public SelectionMode SelectionMode { get; }
        public IDynamicLocaleKey? MultiSelectHintKey => Question.MultiSelect ? new DynamicLocaleKey(LocaleKey.ChatPlugin_MultiSelectHint) : null;
        public List<OptionWrapper> OptionWrappers { get; } = [];
        [ObservableProperty] public partial string? FreeformText { get; set; }

        public QuestionWrapper(ChatPluginQuestion question)
        {
            Question = question;
            SelectionMode = question.MultiSelect ? SelectionMode.Multiple | SelectionMode.Toggle : SelectionMode.Single | SelectionMode.Toggle;

            var hasPreSelected = false;
            if (question.Options is not null)
            {
                foreach (var option in question.Options)
                {
                    var isSelected = option.Recommended && (question.MultiSelect || !hasPreSelected);
                    if (isSelected) hasPreSelected = true;

                    OptionWrappers.Add(new OptionWrapper(option) { IsSelected = isSelected });
                }
            }
        }
    }

    #region Properties

    public static readonly StyledProperty<IReadOnlyList<ChatPluginQuestion>?> QuestionsProperty =
        AvaloniaProperty.Register<AskQuestionCard, IReadOnlyList<ChatPluginQuestion>?>(nameof(Questions));

    public IReadOnlyList<ChatPluginQuestion>? Questions
    {
        get => GetValue(QuestionsProperty);
        set => SetValue(QuestionsProperty, value);
    }

    public static readonly StyledProperty<IRelayCommand<IReadOnlyList<ChatPluginQuestionAnswer>>?> CommandProperty =
        AvaloniaProperty.Register<AskQuestionCard, IRelayCommand<IReadOnlyList<ChatPluginQuestionAnswer>>?>(nameof(Command));

    public IRelayCommand<IReadOnlyList<ChatPluginQuestionAnswer>>? Command
    {
        get => GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    public static readonly DirectProperty<AskQuestionCard, IReadOnlyList<QuestionWrapper>?> WrappedQuestionsProperty =
        AvaloniaProperty.RegisterDirect<AskQuestionCard, IReadOnlyList<QuestionWrapper>?>(
            nameof(WrappedQuestions),
            o => o.WrappedQuestions);

    public IReadOnlyList<QuestionWrapper>? WrappedQuestions
    {
        get;
        private set => SetAndRaise(WrappedQuestionsProperty, ref field, value);
    }

    public static readonly DirectProperty<AskQuestionCard, QuestionWrapper?> CurrentQuestionProperty =
        AvaloniaProperty.RegisterDirect<AskQuestionCard, QuestionWrapper?>(
            nameof(CurrentQuestion),
            o => o.CurrentQuestion);

    public QuestionWrapper? CurrentQuestion
    {
        get;
        private set => SetAndRaise(CurrentQuestionProperty, ref field, value);
    }

    public static readonly DirectProperty<AskQuestionCard, int> CurrentIndexProperty =
        AvaloniaProperty.RegisterDirect<AskQuestionCard, int>(
            nameof(CurrentIndex),
            o => o.CurrentIndex);

    public int CurrentIndex
    {
        get;
        private set => SetAndRaise(CurrentIndexProperty, ref field, value);
    }

    public static readonly DirectProperty<AskQuestionCard, bool> HasPreviousPageProperty =
        AvaloniaProperty.RegisterDirect<AskQuestionCard, bool>(
            nameof(HasPreviousPage),
            o => o.HasPreviousPage);

    public bool HasPreviousPage
    {
        get;
        private set => SetAndRaise(HasPreviousPageProperty, ref field, value);
    }

    public static readonly DirectProperty<AskQuestionCard, bool> HasNextPageProperty =
        AvaloniaProperty.RegisterDirect<AskQuestionCard, bool>(
            nameof(HasNextPage),
            o => o.HasNextPage);

    public bool HasNextPage
    {
        get;
        private set => SetAndRaise(HasNextPageProperty, ref field, value);
    }

    public static readonly StyledProperty<ChatSendKeyMode> SendKeyModeProperty =
        AvaloniaProperty.Register<AskQuestionCard, ChatSendKeyMode>(nameof(SendKeyMode));

    public static readonly DirectProperty<AskQuestionCard, KeyboardShortcut> SubmitShortcutProperty =
        AvaloniaProperty.RegisterDirect<AskQuestionCard, KeyboardShortcut>(
            nameof(SubmitShortcut),
            o => o.SubmitShortcut);

    public static readonly DirectProperty<AskQuestionCard, KeyboardShortcut> NewLineShortcutProperty =
        AvaloniaProperty.RegisterDirect<AskQuestionCard, KeyboardShortcut>(
            nameof(NewLineShortcut),
            o => o.NewLineShortcut);

    /// <summary>
    /// Gets or sets the send-key mode that governs advancing pages, submitting answers, and inserting newlines.
    /// </summary>
    public ChatSendKeyMode SendKeyMode
    {
        get => GetValue(SendKeyModeProperty);
        set => SetValue(SendKeyModeProperty, value);
    }

    /// <summary>
    /// Gets the shortcut displayed and handled for advancing to the next question or submitting answers.
    /// </summary>
    public KeyboardShortcut SubmitShortcut
    {
        get;
        private set => SetAndRaise(SubmitShortcutProperty, ref field, value);
    } = ChatSendKeyMode.Enter.GetSendShortcut();

    /// <summary>
    /// Gets the shortcut displayed and handled for inserting a newline in a freeform answer box.
    /// </summary>
    public KeyboardShortcut NewLineShortcut
    {
        get;
        private set => SetAndRaise(NewLineShortcutProperty, ref field, value);
    } = ChatSendKeyMode.Enter.GetNewLineShortcut();

    #endregion

    private Expander? _expander;
    private ConditionalContentControl? _questionContent;

    public AskQuestionCard()
    {
        AddHandler(KeyDownEvent, HandleKeyDown, RoutingStrategies.Tunnel);
    }

    internal bool TryAcceptKeyboardFocusFromInput(Key key)
    {
        if (CurrentQuestion is not { } question ||
            _expander is { IsExpanded: false } ||
            key is not (Key.Up or Key.Down))
        {
            return false;
        }

        if (question.OptionWrappers.Count == 0)
        {
            return TryFindFreeformTextBox("PART_FreeformTextBox")?.Focus(NavigationMethod.Directional) is true;
        }

        var count = question.OptionWrappers.Count;
        var selectedIndex = FindFirstSelectedIndex(question.OptionWrappers);
        if (!question.Question.MultiSelect)
        {
            if (selectedIndex >= 0 && key == Key.Down && selectedIndex == count - 1 &&
                TryFindFreeformTextBox("PART_OptionalFreeformTextBox") is { } optionalTextBox)
            {
                return optionalTextBox.Focus(NavigationMethod.Directional);
            }

            var targetIndex = selectedIndex >= 0
                ? Math.Clamp(selectedIndex + (key == Key.Down ? 1 : -1), 0, count - 1)
                : key == Key.Up ? count - 1 : 0;
            SelectOnlyOption(question.OptionWrappers, targetIndex);
            return FocusOptionItem(targetIndex);
        }

        var focusIndex = selectedIndex >= 0
            ? selectedIndex
            : key == Key.Up ? count - 1 : 0;
        return FocusOptionItem(focusIndex);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _expander = e.NameScope.Find<Expander>("PART_Expander");
        _questionContent = e.NameScope.Find<ConditionalContentControl>("PART_QuestionContent");
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SendKeyModeProperty)
        {
            var mode = change.GetNewValue<ChatSendKeyMode>();
            SubmitShortcut = mode.GetSendShortcut();
            NewLineShortcut = mode.GetNewLineShortcut();
            return;
        }

        if (change.Property != QuestionsProperty) return;

        var questions = change.GetNewValue<IReadOnlyList<ChatPluginQuestion>?>();
        if (questions is null or { Count: 0 })
        {
            WrappedQuestions = null;
            CurrentQuestion = null;
            return;
        }

        WrappedQuestions = questions.AsValueEnumerable().Select(q => new QuestionWrapper(q)).ToArray();
        NavigateTo(0);
    }

    private void NavigateTo(int index)
    {
        if (WrappedQuestions is null) return;

        CurrentIndex = index;
        CurrentQuestion = WrappedQuestions[index];
        HasPreviousPage = CurrentIndex > 0;
        HasNextPage = CurrentIndex < WrappedQuestions.Count - 1;
        PreviousPageCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(HasPreviousPage))]
    private void PreviousPage()
    {
        if (CurrentIndex <= 0)
        {
            return;
        }

        var shouldRestoreFocus = IsKeyboardFocusWithin;
        NavigateTo(CurrentIndex - 1);
        if (shouldRestoreFocus)
        {
            Dispatcher.UIThread.Post(FocusCurrentQuestionPrimaryTarget, DispatcherPriority.Input);
        }
    }

    [RelayCommand]
    private void NextPage()
    {
        if (WrappedQuestions is null) return;

        if (CurrentIndex < WrappedQuestions.Count - 1)
        {
            var shouldRestoreFocus = IsKeyboardFocusWithin;
            NavigateTo(CurrentIndex + 1);
            if (shouldRestoreFocus)
            {
                Dispatcher.UIThread.Post(FocusCurrentQuestionPrimaryTarget, DispatcherPriority.Input);
            }
        }
        else if (Command is { } command)
        {
            var answers = new ChatPluginQuestionAnswer[WrappedQuestions.Count];
            for (var i = 0; i < WrappedQuestions.Count; i++)
            {
                var question = WrappedQuestions[i];
                var selected = question.OptionWrappers.AsValueEnumerable().Where(x => x.IsSelected).Select(x => x.Option.Content).ToArray();
                answers[i] = new ChatPluginQuestionAnswer(selected, question.FreeformText);
            }

            if (command.CanExecute(answers))
            {
                command.Execute(answers);
            }
        }
    }

    private void HandleKeyDown(object? sender, KeyEventArgs e)
    {
        if (CurrentQuestion is not { } question || _expander is { IsExpanded: false })
        {
            return;
        }

        var focusedTextBox = (e.Source as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true);

        if (e.Key == Key.Left && (e.KeyModifiers == KeyModifiers.Alt || e.KeyModifiers == KeyModifiers.None && focusedTextBox is null))
        {
            if (PreviousPageCommand.CanExecute(null))
            {
                PreviousPageCommand.Execute(null);
                e.Handled = true;
            }

            return;
        }

        if (e.Key == Key.Enter)
        {
            HandleEnterKeyDown(e, focusedTextBox);
            return;
        }

        if (question.OptionWrappers.Count == 0 || focusedTextBox is not null && e.Key is not (Key.Up or Key.Down))
        {
            return;
        }

        if (e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Up or Key.Down:
            {
                HandleOptionVerticalNavigation(e, question, focusedTextBox);
                break;
            }
            case Key.Space:
            {
                var focusedIndex = FindFocusedOptionIndex();
                if (focusedIndex >= 0 && focusedIndex < question.OptionWrappers.Count)
                {
                    ToggleOption(question, focusedIndex);
                    e.Handled = true;
                }
                break;
            }
            case >= Key.D1 and <= Key.D9:
            case >= Key.NumPad1 and <= Key.NumPad9:
            {
                var numberIndex = e.Key is >= Key.D1 and <= Key.D9 ? e.Key - Key.D1 : e.Key - Key.NumPad1;
                if (numberIndex < question.OptionWrappers.Count)
                {
                    FocusOptionItem(numberIndex);
                    if (question.Question.MultiSelect)
                    {
                        question.OptionWrappers[numberIndex].IsSelected = !question.OptionWrappers[numberIndex].IsSelected;
                    }
                    else
                    {
                        SelectOnlyOption(question.OptionWrappers, numberIndex);
                    }

                    e.Handled = true;
                }
                break;
            }
        }
    }

    private void HandleEnterKeyDown(KeyEventArgs e, TextBox? focusedTextBox)
    {
        var isCtrlEnterSend = SendKeyMode == ChatSendKeyMode.CtrlEnter;
        var isSubmit = isCtrlEnterSend
            ? e.KeyModifiers.IsApplicationShortcutModifierOnly()
            : e.KeyModifiers == KeyModifiers.None;
        if (isSubmit)
        {
            NextPageCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (focusedTextBox is null || isCtrlEnterSend || e.KeyModifiers != KeyModifiers.Shift)
        {
            return;
        }

        InsertNewLineAtCaret(focusedTextBox);
        e.Handled = true;
    }

    private void HandleOptionVerticalNavigation(KeyEventArgs e, QuestionWrapper question, TextBox? focusedTextBox)
    {
        var count = question.OptionWrappers.Count;
        if (focusedTextBox is not null)
        {
            if (e.Key == Key.Up && IsCaretOnFirstLine(focusedTextBox))
            {
                var lastIndex = count - 1;
                if (!question.Question.MultiSelect)
                {
                    SelectOnlyOption(question.OptionWrappers, lastIndex);
                }

                FocusOptionItem(lastIndex);
                e.Handled = true;
            }

            return;
        }

        var currentIndex = FindFocusedOptionIndex();
        if (currentIndex < 0)
        {
            currentIndex = FindFirstSelectedIndex(question.OptionWrappers);
        }

        if (e.Key == Key.Down && currentIndex == count - 1 &&
            TryFindFreeformTextBox("PART_OptionalFreeformTextBox") is { } optionalTextBox)
        {
            optionalTextBox.Focus(NavigationMethod.Directional);
            e.Handled = true;
            return;
        }

        var targetIndex = currentIndex < 0
            ? e.Key == Key.Down ? 0 : count - 1
            : Math.Clamp(currentIndex + (e.Key == Key.Down ? 1 : -1), 0, count - 1);

        if (!question.Question.MultiSelect)
        {
            SelectOnlyOption(question.OptionWrappers, targetIndex);
        }

        FocusOptionItem(targetIndex);
        e.Handled = true;
    }

    private void FocusCurrentQuestionPrimaryTarget()
    {
        if (CurrentQuestion is not { } question || _expander is { IsExpanded: false })
        {
            return;
        }

        if (question.OptionWrappers.Count == 0)
        {
            TryFindFreeformTextBox("PART_FreeformTextBox")?.Focus(NavigationMethod.Directional);
            return;
        }

        var selectedIndex = FindFirstSelectedIndex(question.OptionWrappers);
        FocusOptionItem(selectedIndex >= 0 ? selectedIndex : 0);
    }

    private ListBox? TryFindOptionsListBox() =>
        _questionContent?.GetVisualDescendants().OfType<ListBox>().FirstOrDefault(lb => lb.Name == "PART_OptionsListBox");

    private TextBox? TryFindFreeformTextBox(string name) =>
        _questionContent?.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(tb => tb.Name == name);

    private int FindFocusedOptionIndex()
    {
        if (TryFindOptionsListBox() is not { } listBox ||
            TopLevel.GetTopLevel(this)?.FocusManager.GetFocusedElement() is not Visual focused)
        {
            return -1;
        }

        var item = focused.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        return item is null ? -1 : listBox.IndexFromContainer(item);
    }

    private bool FocusOptionItem(int index)
    {
        if (TryFindOptionsListBox() is not { } listBox)
        {
            return false;
        }

        listBox.ScrollIntoView(index);
        var container = listBox.ContainerFromIndex(index);
        if (container is null)
        {
            listBox.UpdateLayout();
            container = listBox.ContainerFromIndex(index) ?? listBox;
        }

        return container.Focus(NavigationMethod.Directional);
    }

    private static int FindFirstSelectedIndex(List<OptionWrapper> wrappers)
    {
        for (var i = 0; i < wrappers.Count; i++)
        {
            if (wrappers[i].IsSelected)
            {
                return i;
            }
        }

        return -1;
    }

    private static void SelectOnlyOption(List<OptionWrapper> wrappers, int selectedIndex)
    {
        for (var i = 0; i < wrappers.Count; i++)
        {
            wrappers[i].IsSelected = i == selectedIndex;
        }
    }

    private static void ToggleOption(QuestionWrapper question, int index)
    {
        var wrappers = question.OptionWrappers;
        var nextState = !wrappers[index].IsSelected;
        if (!question.Question.MultiSelect && nextState)
        {
            SelectOnlyOption(wrappers, index);
            return;
        }

        wrappers[index].IsSelected = nextState;
    }

    private static bool IsCaretOnFirstLine(TextBox textBox)
    {
        var text = textBox.Text;
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        var caret = Math.Clamp(textBox.CaretIndex, 0, text.Length);
        return text.AsSpan(0, caret).IndexOfAny('\r', '\n') < 0;
    }

    private static void InsertNewLineAtCaret(TextBox textBox)
    {
        var text = textBox.Text ?? string.Empty;
        var selectionStart = Math.Clamp(Math.Min(textBox.SelectionStart, textBox.SelectionEnd), 0, text.Length);
        var selectionEnd = Math.Clamp(Math.Max(textBox.SelectionStart, textBox.SelectionEnd), 0, text.Length);
        var newLine = Environment.NewLine;

        textBox.Text = string.Concat(text.AsSpan(0, selectionStart), newLine, text.AsSpan(selectionEnd));
        var nextCaret = selectionStart + newLine.Length;
        textBox.CaretIndex = nextCaret;
        textBox.SelectionStart = nextCaret;
        textBox.SelectionEnd = nextCaret;
    }
}