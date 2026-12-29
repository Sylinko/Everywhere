using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;
using ShadUI;

namespace Everywhere.Views;

[TemplatePart("PART_ReasonTextBox", typeof(TextBox))]
public sealed partial class ConsentDecisionCard : Card
{
    /// <summary>
    /// Defines the <see cref="RememberMasks"/> property.
    /// </summary>
    public static readonly StyledProperty<RequestConsentRememberMasks> RememberMasksProperty =
        AvaloniaProperty.Register<ConsentDecisionCard, RequestConsentRememberMasks>(nameof(RememberMasks), RequestConsentRememberMasks.All);

    /// <summary>
    /// Gets or sets a value indicating whether the user can choose to remember their decision.
    /// </summary>
    public RequestConsentRememberMasks RememberMasks
    {
        get => GetValue(RememberMasksProperty);
        set => SetValue(RememberMasksProperty, value);
    }

    /// <summary>
    /// Defines the <see cref="CustomOptions"/> property.
    /// </summary>
    public static readonly StyledProperty<IReadOnlyList<RequestConsentCustomOption>?> CustomOptionsProperty =
        AvaloniaProperty.Register<ConsentDecisionCard, IReadOnlyList<RequestConsentCustomOption>?>(nameof(CustomOptions));

    /// <summary>
    /// Gets or sets the CustomOptions
    /// </summary>
    public IReadOnlyList<RequestConsentCustomOption>? CustomOptions
    {
        get => GetValue(CustomOptionsProperty);
        set => SetValue(CustomOptionsProperty, value);
    }

    /// <summary>
    /// Defines the <see cref="CanDenyWithReason"/> property.
    /// </summary>
    public static readonly StyledProperty<bool> CanDenyWithReasonProperty =
        AvaloniaProperty.Register<ConsentDecisionCard, bool>(nameof(CanDenyWithReason), true);

    /// <summary>
    /// Gets or sets a value indicating whether the user can choose to deny with a reason.
    /// </summary>
    public bool CanDenyWithReason
    {
        get => GetValue(CanDenyWithReasonProperty);
        set => SetValue(CanDenyWithReasonProperty, value);
    }

    /// <summary>
    /// Defines the <see cref="IsReasonInputVisible"/> property.
    /// </summary>
    public static readonly StyledProperty<bool> IsReasonInputVisibleProperty =
        AvaloniaProperty.Register<ConsentDecisionCard, bool>(nameof(IsReasonInputVisible));

    /// <summary>
    /// Gets or sets a value indicating whether the reason input field is visible.
    /// </summary>
    public bool IsReasonInputVisible
    {
        get => GetValue(IsReasonInputVisibleProperty);
        set => SetValue(IsReasonInputVisibleProperty, value);
    }

    /// <summary>
    /// Defines the <see cref="Reason"/> property.
    /// </summary>
    public static readonly StyledProperty<string?> ReasonProperty =
        AvaloniaProperty.Register<ConsentDecisionCard, string?>(nameof(Reason));

    /// <summary>
    /// Gets or sets the reason for denying the permission request, if applicable.
    /// </summary>
    public string? Reason
    {
        get => GetValue(ReasonProperty);
        set => SetValue(ReasonProperty, value);
    }

    /// <summary>
    /// Defines the <see cref="Command"/> property.
    /// </summary>
    public static readonly StyledProperty<IRelayCommand<ConsentDecision>?> CommandProperty =
        AvaloniaProperty.Register<ConsentDecisionCard, IRelayCommand<ConsentDecision>?>(nameof(Command));

    /// <summary>
    /// Gets or sets the command to execute when the user submits their consent decision. The command parameter will be a <see cref="ConsentDecision"/> containing the user's decision and optional reason.
    /// </summary>
    public IRelayCommand<ConsentDecision>? Command
    {
        get => GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    /// <summary>
    /// Defines the <see cref="ReviewHandler"/> property.
    /// </summary>
    public static readonly StyledProperty<IConsentApprovalReviewHandler?> ReviewHandlerProperty =
        AvaloniaProperty.Register<ConsentDecisionCard, IConsentApprovalReviewHandler?>(nameof(ReviewHandler));

    /// <summary>
    /// Gets or sets the handler that performs on-demand AI approval review from this card.
    /// </summary>
    public IConsentApprovalReviewHandler? ReviewHandler
    {
        get => GetValue(ReviewHandlerProperty);
        set => SetValue(ReviewHandlerProperty, value);
    }

    /// <summary>
    /// Defines the <see cref="IsReviewing"/> property.
    /// </summary>
    public static readonly StyledProperty<bool> IsReviewingProperty =
        AvaloniaProperty.Register<ConsentDecisionCard, bool>(nameof(IsReviewing));

    /// <summary>
    /// Gets or sets whether an on-demand AI approval review is currently in progress.
    /// </summary>
    public bool IsReviewing
    {
        get => GetValue(IsReviewingProperty);
        set => SetValue(IsReviewingProperty, value);
    }

    /// <summary>
    /// Defines the <see cref="ReviewFeedbackKey"/> property.
    /// </summary>
    public static readonly StyledProperty<IDynamicLocaleKey?> ReviewFeedbackKeyProperty =
        AvaloniaProperty.Register<ConsentDecisionCard, IDynamicLocaleKey?>(nameof(ReviewFeedbackKey));

    /// <summary>
    /// Gets or sets the localized risk or failure message returned by the latest AI approval review.
    /// </summary>
    public IDynamicLocaleKey? ReviewFeedbackKey
    {
        get => GetValue(ReviewFeedbackKeyProperty);
        set => SetValue(ReviewFeedbackKeyProperty, value);
    }

    public bool CanAllowSession => RememberMasks.HasFlag(RequestConsentRememberMasks.AllowSession);

    public bool CanAlwaysAllow => RememberMasks.HasFlag(RequestConsentRememberMasks.AlwaysAllow);

    public bool HasMoreCommands => CanAllowSession | CanAlwaysAllow | CustomOptions is { Count: > 0 };

    private bool CanAct => !IsReviewing;

    private bool CanReview => !IsReviewing && ReviewHandler is not null;

    private CancellationTokenSource? _confirmCts;
    private CancellationTokenSource? _reviewCts;
    private TextBox? _reasonTextBox;

    public ConsentDecisionCard()
    {
        AddHandler(KeyDownEvent, HandleKeyDown, RoutingStrategies.Tunnel);
    }

    internal bool TryCancelReasonInput()
    {
        if (!IsReasonInputVisible)
        {
            return false;
        }

        IsReasonInputVisible = false;
        return true;
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _reasonTextBox = e.NameScope.Find<TextBox>("PART_ReasonTextBox");
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsReasonInputVisibleProperty && change.GetNewValue<bool>())
        {
            Dispatcher.UIThread.Post(
                () =>
                {
                    _reasonTextBox?.Focus();
                    _reasonTextBox?.SelectAll();
                },
                DispatcherPriority.Input);
            return;
        }

        if (change.Property != IsReviewingProperty && change.Property != ReviewHandlerProperty) return;

        SubmitCommand.NotifyCanExecuteChanged();
        SetIsReasonInputVisibleCommand.NotifyCanExecuteChanged();
        ReviewOnceCommand.NotifyCanExecuteChanged();
        EnableAutoApprovalCommand.NotifyCanExecuteChanged();
    }

    private void HandleKeyDown(object? sender, KeyEventArgs e)
    {
        if (!IsReasonInputVisible)
        {
            return;
        }

        switch (e)
        {
            case { Key: Key.Enter, KeyModifiers: KeyModifiers.None }
                when !string.IsNullOrEmpty(Reason) && SubmitCommand.CanExecute(ConsentDecisionKind.Deny):
            {
                SubmitCommand.Execute(ConsentDecisionKind.Deny);
                e.Handled = true;
                break;
            }
            case { Key: Key.Escape, KeyModifiers: KeyModifiers.None }:
            {
                IsReasonInputVisible = false;
                e.Handled = true;
                break;
            }
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _confirmCts?.Cancel();
        _reviewCts?.Cancel();
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private void Submit(object parameter)
    {
        if (Command is not { } command) return;

        var result = parameter switch
        {
            ConsentDecisionKind decision => new ConsentDecision(decision, decision == ConsentDecisionKind.Deny && CanDenyWithReason ? Reason : null),
            RequestConsentCustomOption customOption => new ConsentDecision(ConsentDecisionKind.Custom, null, customOption),
            _ => throw new ArgumentOutOfRangeException(nameof(parameter), parameter, "Invalid parameter type for Submit command.")
        };
        if (command.CanExecute(result)) command.Execute(result);
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private void SetIsReasonInputVisible(bool isVisible)
    {
        IsReasonInputVisible = isVisible && CanDenyWithReason;
    }

    [RelayCommand(CanExecute = nameof(CanReview))]
    private Task ReviewOnceAsync() => ReviewHandler is { } handler ? ExecuteReviewAsync(handler.ReviewOnceAsync) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanReview))]
    private async Task EnableAutoApprovalAsync()
    {
        if (ReviewHandler is not { } handler || IsReviewing || handler.RequestCancellationToken.IsCancellationRequested) return;

        if (handler.NeedsAutoApprovalConfirmation)
        {
            if (DialogManager.ResolveHost(TopLevel.GetTopLevel(this)) is not { } dialogHost) return;

            using var confirmCts = CancellationTokenSource.CreateLinkedTokenSource(handler.RequestCancellationToken);
            var previousConfirmCts = Interlocked.Exchange(ref _confirmCts, confirmCts);
            previousConfirmCts?.Cancel();

            bool isConfirmed;
            try
            {
                isConfirmed = await ToolApprovalIntroduction.ConfirmEnableAsync(dialogHost, ToolApprovalMode.Auto, confirmCts.Token);
            }
            catch (OperationCanceledException) when (confirmCts.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                if (ReferenceEquals(_confirmCts, confirmCts))
                {
                    _confirmCts = null;
                }
            }

            if (!isConfirmed || confirmCts.IsCancellationRequested || !ReferenceEquals(ReviewHandler, handler)) return;
            handler.AcknowledgeAutoApproval();
        }

        if (handler.RequestCancellationToken.IsCancellationRequested || !ReferenceEquals(ReviewHandler, handler)) return;

        await ExecuteReviewAsync(handler.EnableAutoApprovalAndReviewAsync);
    }

    private async Task ExecuteReviewAsync(Func<CancellationToken, Task<ToolApprovalResult>> reviewOperation)
    {
        var cts = new CancellationTokenSource();
        var previousCts = Interlocked.Exchange(ref _reviewCts, cts);
        if (previousCts is not null)
        {
            previousCts.Cancel();
            previousCts.Dispose();
        }

        IsReviewing = true;
        ReviewFeedbackKey = null;
        try
        {
            var result = await reviewOperation(cts.Token);

            // A review can finish after its card has left the conversation.
            if (cts.IsCancellationRequested) return;

            if (result.IsAllowed)
            {
                IsReviewing = false;
                Submit(ConsentDecisionKind.AllowOnce);
                return;
            }

            ReviewFeedbackKey = new DirectLocaleKey(result.FormatReason());
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ReviewFeedbackKey = ex.GetFriendlyMessage();
        }
        finally
        {
            if (ReferenceEquals(_reviewCts, cts))
            {
                _reviewCts = null;
            }

            cts.Dispose();
            IsReviewing = false;
        }
    }
}