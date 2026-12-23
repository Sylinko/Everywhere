using Everywhere.Chat;
using MessagePack;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Everywhere.Storage;

partial class ChatTurnStorage
{
    /// <inheritdoc />
    public async Task<ChatHistoryPage> ReadHistoryPageAsync(
        int take,
        ChatHistoryCursor? cursor = null,
        ChatHistoryView view = ChatHistoryView.Recent,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = view switch
        {
            ChatHistoryView.Archived => db.Chats.AsNoTracking().Where(row => row.ArchivedAt != null),
            ChatHistoryView.Temporary => db.Chats.AsNoTracking().Where(row => row.ArchivedAt == null && row.IsTemporary),
            _ => db.Chats.AsNoTracking().Where(row => row.ArchivedAt == null)
        };
        if (cursor is not null)
        {
            query = query.Where(row => cursor.IsPinned && !row.IsPinned ||
                row.IsPinned == cursor.IsPinned && (row.LastUserMessageAt < cursor.LastUserMessageAt ||
                    // EF's SQLite provider translates Guid.CompareTo to the same SQL comparison used by ORDER BY.
                    // ReSharper disable once EntityFramework.UnsupportedServerSideFunctionCall
                    row.LastUserMessageAt == cursor.LastUserMessageAt && row.Id.CompareTo(cursor.Id) < 0));
        }

        var rows = await query
            .OrderByDescending(row => row.IsPinned)
            .ThenByDescending(row => row.LastUserMessageAt)
            .ThenByDescending(row => row.Id)
            .Take(take + 1)
            .ToArrayAsync(cancellationToken);
        var items = rows.AsValueEnumerable().Take(take).Select(ChatMetadataMapper.Materialize).ToArray();
        var nextCursor = rows.Length > take
            ? new ChatHistoryCursor(rows[take - 1].IsPinned, rows[take - 1].LastUserMessageAt, rows[take - 1].Id)
            : null;
        return new ChatHistoryPage(items, nextCursor);
    }

    /// <inheritdoc />
    public async Task<ChatTurnPreviewSnapshot?> ReadLastTurnPreviewAsync(
        Guid chatId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Database.OpenConnectionAsync(cancellationToken);
        await using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        await using var readScope = await db.Database.UseTransactionAsync(transaction, cancellationToken);

        var topology = await db.Nodes
            .AsNoTracking()
            .Where(row => row.ChatContextId == chatId)
            .Select(row => new
            {
                row.Id,
                row.ParentId,
                row.TurnId,
                row.ChoiceChildId,
                row.MessageKind
            })
            .ToArrayAsync(cancellationToken);
        if (topology.Length == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        var nodesById = topology.ToDictionary(row => row.Id);
        var root = topology.FirstOrDefault(row => row.ParentId is null);
        if (root is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        var selectedPath = new List<Guid>();
        var visited = new HashSet<Guid>();
        var current = root;
        while (current is not null && visited.Add(current.Id))
        {
            selectedPath.Add(current.Id);
            current = current.ChoiceChildId is { } childId && nodesById.TryGetValue(childId, out var next)
                ? next
                : null;
        }

        Guid? lastTurnId = null;
        for (var index = selectedPath.Count - 1; index >= 0; index--)
        {
            if (nodesById[selectedPath[index]].TurnId is { } turnId)
            {
                lastTurnId = turnId;
                break;
            }
        }

        if (lastTurnId is not { } targetTurnId)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        var previewNodeIds = new List<Guid>();
        foreach (var nodeId in selectedPath)
        {
            var node = nodesById[nodeId];
            if (node.TurnId == targetTurnId &&
                (node.Id == targetTurnId || node.MessageKind is ChatMessageKind.Assistant or ChatMessageKind.Action))
            {
                previewNodeIds.Add(node.Id);
            }
        }

        if (previewNodeIds.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        var payloads = await db.Nodes
            .AsNoTracking()
            .Where(row => row.ChatContextId == chatId && previewNodeIds.Contains(row.Id))
            .Select(row => new { row.Id, row.Payload })
            .ToArrayAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var payloadsById = payloads.ToDictionary(row => row.Id, row => row.Payload);
        var orderedMessages = new List<ChatMessage>(previewNodeIds.Count);
        try
        {
            foreach (var nodeId in previewNodeIds)
            {
                if (!payloadsById.TryGetValue(nodeId, out var payload))
                {
                    continue;
                }

                var message = MessagePackSerializer.Deserialize<ChatMessage>(payload, cancellationToken: cancellationToken);
                orderedMessages.Add(message);
            }

            return ChatTurnPreviewExtractor.Extract(orderedMessages);
        }
        finally
        {
            foreach (var message in orderedMessages)
            {
                if (message is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Updates explicitly changed fields without loading nodes or changing archive state.
    /// An unsaved empty conversation is inserted only with its first actual node batch.
    /// </summary>
    public async Task SaveChatContextMetadataAsync(ChatMetadataWrite metadata, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await UpdateMetadataAsync(db, metadata, cancellationToken);
        foreach (var field in metadata.ChangedFields)
        {
            await RecordSyncFieldAsync(db, metadata.Snapshot.Id, field.Key, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }
}