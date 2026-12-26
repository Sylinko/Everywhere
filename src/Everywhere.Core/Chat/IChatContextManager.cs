using CommunityToolkit.Mvvm.Input;
using Everywhere.Collections;

namespace Everywhere.Chat;

/// <summary>
/// Captures conversation identity and selection state before an asynchronous operation
/// so deferred new-chat activation can verify that no navigation occurred or was pending.
/// </summary>
/// <param name="Context">The current root conversation when the operation started.</param>
/// <param name="Version">The selection version observed when the operation started.</param>
/// <param name="WasSwitching">Whether an asynchronous history switch was already in progress.</param>
public readonly record struct ChatNavigationSnapshot(
    RootChatContext Context,
    long Version,
    bool WasSwitching
);

/// <summary>
/// Owns the current root conversation and the incrementally materialized chat-history presentation.
/// </summary>
public interface IChatContextManager : IIncrementalLoader
{
    /// <summary>
    /// Gets the current root context.
    /// </summary>
    RootChatContext Current { get; }

    /// <summary>
    /// Gets or sets the current conversation metadata. Setting this loads its root context. A binding may temporarily assign null to indicate no selection.
    /// </summary>
    ChatMetadata? CurrentMetadata { get; set; }

    /// <summary>
    /// Captures the current conversation and navigation state on the UI thread.
    /// </summary>
    ChatNavigationSnapshot CaptureNavigationSnapshot();

    /// <summary>
    /// Returns whether a new chat can be started without superseding any navigation since <paramref name="snapshot"/>.
    /// </summary>
    bool CanCreateNewIfUnchanged(ChatNavigationSnapshot snapshot);

    /// <summary>
    /// Starts a new chat when no navigation was pending or occurred since <paramref name="snapshot"/>.
    /// </summary>
    bool TryCreateNewIfUnchanged(ChatNavigationSnapshot snapshot);

    /// <summary>
    /// Re-evaluates relative date sections for currently materialized history without clearing loaded rows.
    /// </summary>
    void RefreshHistorySections();

    /// <summary>
    /// Tries to retrieve a last-turn preview from an already loaded conversation or the bounded preview cache.
    /// Returns <see langword="false"/> when a cold storage read is required.
    /// </summary>
    bool TryGetLastTurnPreview(ChatMetadata metadata, out ChatTurnPreviewSnapshot? preview);

    /// <summary>
    /// Retrieves a last-turn preview, preferring live in-memory state and falling back to a lightweight storage read.
    /// </summary>
    Task<ChatTurnPreviewSnapshot?> GetLastTurnPreviewAsync(
        ChatMetadata metadata,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the stable, dynamically grouped portion of history materialized so far.
    /// </summary>
    IReadOnlyBindableList<ChatHistorySection> AllHistory { get; }

    /// <summary>
    /// Gets or sets the text used to filter incrementally materialized history.
    /// </summary>
    string? HistorySearchQuery { get; set; }

    /// <summary>
    /// Gets or sets whether title misses may inspect user and assistant text content. Tool calls and
    /// tool results never participate in this search. Content changes re-evaluate matches after a
    /// local history save, rather than restarting the search for every streamed token.
    /// </summary>
    bool HistorySearchIncludesContent { get; set; }

    /// <summary>
    /// Gets the number of running chat contexts in the background.
    /// </summary>
    int BackgroundBusyCount { get; }

    /// <summary>
    /// Gets the number of unacknowledged notifications from background chat contexts.
    /// </summary>
    int BackgroundNotificationCount { get; }

    /// <summary>
    /// Gets the command that creates and activates a new root conversation.
    /// </summary>
    IRelayCommand CreateNewCommand { get; }

    /// <summary>
    /// Gets or sets the recent, temporary, or archived history filter.
    /// </summary>
    ChatHistoryView HistoryView { get; set; }

    /// <summary>
    /// Stops owned work, saves its final changes, and archives a saved conversation as read-only.
    /// </summary>
    Task ArchiveAsync(ChatMetadata metadata);

    /// <summary>
    /// Gets whether the canonical root owns work that can change the chat, without loading it.
    /// Read-only follow-ups are canceled silently when archiving.
    /// </summary>
    bool HasRunningWork(ChatMetadata metadata);

    /// <summary>
    /// Saves pinning before publishing it on canonical metadata. Pinning does not change retention.
    /// </summary>
    Task SetPinnedAsync(ChatMetadata metadata, bool isPinned);

    /// <summary>
    /// Renames canonical metadata without loading history. An open root applies the change in its execution domain.
    /// </summary>
    Task RenameAsync(ChatMetadata metadata, string? topic);

    /// <summary>
    /// Restores a conversation to the active listing.
    /// </summary>
    Task RestoreAsync(ChatMetadata metadata);

    /// <summary>
    /// Follows already-merged durable choices without storage writes or local edit intents.
    /// Returns false if active work owns the reading path. The caller owns navigation
    /// prewarming, positioning, and cancellation.
    /// </summary>
    Task<bool> ViewSyncedBranchAsync(RootChatContext root, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes an inactive conversation after the presentation obtains confirmation.
    /// Completion confirms removal from storage; navigation to another chat may still be preparing.
    /// </summary>
    Task DeletePermanentlyAsync(ChatMetadata metadata);

    /// <summary>
    /// Creates and activates a separate conversation with explicit retention, independently of the new-chat preference.
    /// </summary>
    RootChatContext CreateChat(bool isTemporary);

    /// <summary>
    /// Commits pending history and permanent retention together, then publishes the existing metadata.
    /// Empty chats only change in-memory retention and remain unsaved until their first message.
    /// </summary>
    Task PersistChatAsync(ChatMetadata metadata);

    /// <summary>
    /// Loads the canonical root for the given metadata; consumers explicitly load the bodies they need.
    /// </summary>
    Task<RootChatContext?> LoadChatContextAsync(ChatMetadata metadata, CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits for earlier writes and saves the pending batch without the normal debounce delay.
    /// Failures remain queued and are reported to the caller, including application shutdown.
    /// </summary>
    Task FlushPendingSavesAsync();

    /// <summary>
    /// Commits pending changes for this conversation's root before a dependent operation.
    /// </summary>
    Task FlushPendingChatAsync(ChatContext context, CancellationToken cancellationToken);
}