namespace Everywhere.Chat.Permissions;

/// <summary>
/// Handles on-demand AI approval review and automatic-mode enablement initiated from a pending consent card.
/// </summary>
public interface IConsentApprovalReviewHandler
{
    /// <summary>
    /// Gets the cancellation token linked to the pending consent request lifetime.
    /// </summary>
    CancellationToken RequestCancellationToken { get; }

    /// <summary>
    /// Gets whether enabling automatic approval requires showing the first-use confirmation dialog.
    /// </summary>
    bool NeedsAutoApprovalConfirmation { get; }

    /// <summary>
    /// Persists that the user has acknowledged the first-use automatic approval dialog.
    /// </summary>
    void AcknowledgeAutoApproval();

    /// <summary>
    /// Reviews the pending consent request once without changing the active approval mode or mutating denial state.
    /// </summary>
    Task<ToolApprovalResult> ReviewOnceAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Switches both the persisted setting and the active generation to automatic approval,
    /// then reviews the pending consent request.
    /// </summary>
    Task<ToolApprovalResult> EnableAutoApprovalAndReviewAsync(CancellationToken cancellationToken);
}
