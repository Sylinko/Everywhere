using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Chat;
using LiveMarkdown.Avalonia;
using Markdig;
using Markdig.Syntax;
using Serilog;

namespace Everywhere.Views;

/// <summary>
/// Owns one source's parsed Markdown cache. UI-thread requests coalesce to one active parse and
/// the latest pending source version; successful intermediate versions remain displayable.
/// </summary>
/// <remarks>
/// Refresh, preparation, and disposal are UI-thread-owned. Only parsing a captured text snapshot
/// runs on a worker. Window cancellation stops a caller's wait, not the shared parse.
/// </remarks>
public sealed partial class ChatMarkdownPresentation : ObservableObject, IDisposable
{
    /// <summary>
    /// Gets the latest accepted document. Parsing does not change the chat model or persistence state.
    /// </summary>
    [ObservableProperty]
    public partial MarkdownDocumentUpdate? DocumentUpdate { get; private set; }

    /// <summary>
    /// Limits streaming refresh frequency without postponing the first parse or explicit preparation.
    /// </summary>
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(33);

    private Task? _parseTask;
    private DispatcherTimer? _refreshTimer;
    private long _lastCommitTimestamp;
    private int _committedLength;
    private bool _isDisposed;
    private long _epoch;
    private readonly ChatTextBuffer _source;
    private readonly ChatTextSubscription _subscription;

    /// <summary>
    /// Owns observation for a retained output row or an explicitly realized detail renderer.
    /// Initial preparation remains explicit; subsequent source changes refresh this cache only.
    /// </summary>
    public ChatMarkdownPresentation(ChatTextBuffer source)
    {
        _source = source;
        _subscription = new ChatTextSubscription(source, Refresh);
        _epoch = source.Epoch;
    }

    /// <summary>
    /// Requests the latest source value without queuing one parse for every streamed token.
    /// </summary>
    public void Refresh()
    {
        if (_isDisposed)
        {
            return;
        }

        InvalidateReplacedDocument();
        if (DocumentUpdate?.Version == _source.Version || _parseTask is { IsCompleted: false } || _refreshTimer is { IsEnabled: true })
        {
            return;
        }

        if (DocumentUpdate is not null)
        {
            var remaining = RefreshInterval - Stopwatch.GetElapsedTime(_lastCommitTimestamp);
            if (remaining > TimeSpan.Zero)
            {
                // Sample the latest snapshot when the timer fires. More tokens do not postpone it.
                if (_refreshTimer is null)
                {
                    // A due refresh must not keep replenishing work ahead of pending input.
                    _refreshTimer = new DispatcherTimer(DispatcherPriority.Background);
                    _refreshTimer.Tick += delegate
                    {
                        if (!_isDisposed)
                        {
                            GetOrStartParse();
                        }
                    };
                }

                _refreshTimer.Interval = remaining;
                _refreshTimer.Start();
                return;
            }
        }

        GetOrStartParse();
    }

    /// <summary>
    /// Waits for a valid document covering the version observed on entry. Later appends do not
    /// extend this target; clearing the source requires a document from its replacement epoch.
    /// Cancellation affects only this wait, so an already-visible row keeps parsing normally.
    /// </summary>
    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        var targetVersion = _source.Version;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            InvalidateReplacedDocument();
            if (DocumentUpdate is { } update && update.Version >= targetVersion)
            {
                return;
            }

            await GetOrStartParse().WaitAsync(cancellationToken);
        }
    }

    private void InvalidateReplacedDocument()
    {
        if (_epoch != _source.Epoch)
        {
            _epoch = _source.Epoch;
            _refreshTimer?.Stop();
            _committedLength = 0;
            DocumentUpdate = null;
        }
    }

    private Task GetOrStartParse()
    {
        // Preparation comes here directly, bypassing any scheduled streaming refresh.
        _refreshTimer?.Stop();
        if (_parseTask is { IsCompleted: false })
        {
            return _parseTask;
        }

        var task = ParseAsync(_source.CaptureSnapshot());
        _parseTask = task;
        ObserveParseAsync(task).Detach();
        return task;
    }

    private void Commit(ChatTextSnapshot snapshot, MarkdownDocument document)
    {
        if (_isDisposed || _source.Epoch != snapshot.Epoch)
        {
            return;
        }

        var previous = DocumentUpdate;
        if (previous is not null && _epoch == snapshot.Epoch && previous.Version >= snapshot.Version)
        {
            return;
        }

        var start = _committedLength;
        var length = snapshot.Text.Length;
        var isAppend = _epoch == snapshot.Epoch && length >= start;
        _epoch = snapshot.Epoch;
        _committedLength = length;
        _lastCommitTimestamp = Stopwatch.GetTimestamp();

        // Appending or editing reference definitions (e.g. "[1]: https://...") changes earlier
        // blocks that referenced the label while it was still unresolved plain text, so emit a Full
        // update instead of an append-only Incremental range.
        if (previous is not null && isAppend && !HasChangedReferenceDefinitions(previous.Document, document))
        {
            var change = new ObservableStringBuilderChangedEventArgs(start, length - start, length, snapshot.Version);
            DocumentUpdate = new MarkdownDocumentUpdate.Incremental(previous, document, change);
        }
        else
        {
            DocumentUpdate = new MarkdownDocumentUpdate.Full(document, snapshot.Version);
        }
    }

    private static bool HasChangedReferenceDefinitions(MarkdownDocument previous, MarkdownDocument current)
    {
        var previousLinks = GetLinkReferenceDefinitions(previous)?.Links;
        var currentLinks = GetLinkReferenceDefinitions(current)?.Links;

        var previousCount = previousLinks?.Count ?? 0;
        var currentCount = currentLinks?.Count ?? 0;
        if (previousCount != currentCount)
        {
            return true;
        }

        if (currentCount == 0 || previousLinks is null || currentLinks is null)
        {
            return false;
        }

        foreach (var (label, currentDefinition) in currentLinks)
        {
            if (!previousLinks.TryGetValue(label, out var previousDefinition) ||
                !string.Equals(previousDefinition.Url, currentDefinition.Url, StringComparison.Ordinal) ||
                !string.Equals(previousDefinition.Title, currentDefinition.Title, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static LinkReferenceDefinitionGroup? GetLinkReferenceDefinitions(MarkdownDocument document)
    {
        for (var i = document.Count - 1; i >= 0; i--)
        {
            if (document[i] is LinkReferenceDefinitionGroup blockGroup)
            {
                return blockGroup;
            }
        }

        return null;
    }

    private async Task ParseAsync(ChatTextSnapshot snapshot)
    {
        var document = await Task.Run(() => Markdown.Parse(snapshot.Text, MarkdownUpdateProducer.DefaultPipeline)).ConfigureAwait(false);
        // Every visual update yields to pending input, including explicit preparation and catch-up.
        // Keep this commit in the shared task so waiting for UI capacity cannot queue more parses.
        await Dispatcher.UIThread.InvokeAsync(() => Commit(snapshot, document), DispatcherPriority.Background);
    }

    private async Task ObserveParseAsync(Task task)
    {
        try
        {
            await task;
            // Each shared task ends after one commit, not after the whole stream catches up.
            // Preheating can finish while this observer requests the next source version.
            Refresh();
        }
        catch (Exception exception)
        {
            // Keep the shared task faulted for its waiters. Do not immediately retry a failed parse.
            Log.Error(exception, "Failed to parse chat Markdown.");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _isDisposed = true;
        _subscription.Dispose();
        _refreshTimer?.Stop();
        _committedLength = 0;
        DocumentUpdate = null;
    }
}
