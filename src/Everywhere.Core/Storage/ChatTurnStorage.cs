using Everywhere.Chat;
using Everywhere.Database;
using MessagePack;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;

namespace Everywhere.Storage;

/// <summary>
/// Reads the v2 topology eagerly and materializes payloads only at explicit turn boundaries.
/// Runtime identity and loading coordination belong to the context manager.
/// </summary>
public sealed partial class ChatTurnStorage(IDbContextFactory<ChatV2DbContext> dbFactory) : IChatContextStorage
{
    /// <summary>
    /// Opens a conversation, including archived conversations, without reading its historical payloads.
    /// </summary>
    public async Task<ChatData> GetChatContextAsync(ChatMetadata metadata, CancellationToken cancellationToken = default)
    {
        var chatId = metadata.Id;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Database.OpenConnectionAsync(cancellationToken);
        await using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        await using var readScope = await db.Database.UseTransactionAsync(transaction, cancellationToken);
        var (topology, subagents) = await ReadTopologyAsync(db, chatId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var data = Materialize(metadata, topology);
        foreach (var child in subagents)
        {
            data.AttachSubagent(Materialize(child.Metadata, child.Nodes));
        }

        return data;
    }

    internal static ChatData Materialize(ChatMetadata metadata, ChatNodeTopology[] topology)
    {
        var nodes = topology.AsValueEnumerable().ToDictionary(
            row => row.Id,
            row => new ChatMessageNode(row.Id, row.MessageKind, row.TurnId, row.CreatedAt, row.UpdatedAt)
            {
                SummaryThroughNodeId = row.SummaryThroughNodeId,
            });
        var rootRow = topology.AsValueEnumerable().Single(row => row.ParentId is null);
        var root = nodes[rootRow.Id];
        root.TryLoadMessage(new RootChatMessage());

        foreach (var row in topology)
        {
            var node = nodes[row.Id];
            node.SetChoiceChild(row.ChoiceChildId);
            if (row.ParentId is { } parentId)
            {
                var parent = nodes[parentId];
                parent.AddChild(node.Id);
                node.Parent = parent;
            }
        }

        nodes.Remove(root.Id);
        var data = new ChatData(metadata, nodes.Values, root);
        foreach (var row in topology)
        {
            var node = data.FindNode(row.Id) ?? throw new InvalidDataException("A topology node is missing from its data.");
            if (node.Turn?.Id != row.TurnId)
            {
                data.Dispose();
                throw new InvalidDataException("Persisted turn membership does not match the parent path.");
            }
        }

        metadata.IsPersisted = true;
        return data;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, ChatMessage>> LoadMessagesAsync(Guid chatId, Guid? turnId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Database.OpenConnectionAsync(cancellationToken);
        await using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        await using var readScope = await db.Database.UseTransactionAsync(transaction, cancellationToken);
        var rows = await db.Nodes
            .AsNoTracking()
            .Where(row => row.ChatContextId == chatId && row.TurnId == turnId && row.MessageKind != ChatMessageKind.SubagentRoot)
            .Select(row => new { row.Id, row.Payload })
            .ToArrayAsync(cancellationToken);
        var nodeIds = rows.AsValueEnumerable().Select(row => row.Id).ToArray();
        var blobs = await (
            from reference in db.NodeBlobs
            join blob in db.Blobs on reference.BlobSha256 equals blob.Sha256
            where reference.ChatContextId == chatId && ((IEnumerable<Guid>)nodeIds).Contains(reference.ChatNodeId)
            select blob).AsNoTracking().Distinct().ToDictionaryAsync(blob => blob.Sha256, cancellationToken);

        var messages = new Dictionary<Guid, ChatMessage>(rows.Length);
        try
        {
            foreach (var row in rows)
            {
                var message = MessagePackSerializer.Deserialize<ChatMessage>(row.Payload, cancellationToken: cancellationToken);
                messages.Add(row.Id, message);
                foreach (var file in ChatMessageResources.GetFileAttachments(message))
                {
                    if (blobs.TryGetValue(file.Sha256, out var blob) && !string.IsNullOrEmpty(blob.LocalPath))
                    {
                        file.FilePath = blob.LocalPath;
                    }
                }
            }

            await BindToolFilesAsync(db, messages.Values, cancellationToken, blobs);
            await transaction.CommitAsync(cancellationToken);
            return messages;
        }
        catch
        {
            foreach (var message in messages.Values.OfType<IDisposable>())
            {
                message.Dispose();
            }

            throw;
        }
    }

    // Frozen v2 nodes arrive as opaque bodies. Bind only materialized manifests, by
    // content identity, even when this device has no NodeBlobs row for the new node yet.
    private static async Task BindToolFilesAsync(
        ChatV2DbContext db,
        IEnumerable<ChatMessage> messages,
        CancellationToken cancellationToken,
        Dictionary<string, BlobEntity>? knownBlobs = null)
    {
        var files = messages.SelectMany(ChatMessageResources.GetToolFiles).ToArray();
        if (files.Length == 0) return;
        var blobs = knownBlobs ?? new Dictionary<string, BlobEntity>();
        var missing = files.Select(file => file.Sha256).Where(hash => !blobs.ContainsKey(hash)).Distinct().ToArray();
        if (missing.Length > 0)
        {
            var available = await db.Blobs.AsNoTracking().Where(blob => missing.Contains(blob.Sha256)).ToListAsync(cancellationToken);
            foreach (var blob in available)
            {
                blobs.Add(blob.Sha256, blob);
            }
        }
        foreach (var file in files)
        {
            file.Attachment.FilePath = blobs.TryGetValue(file.Sha256, out var blob)
                ? BlobStorage.ResolveSnapshotPath(blob, file.MimeType) ?? string.Empty
                : string.Empty;
        }
    }

    /// <summary>
    /// Reads retained user text without materializing covered assistant/tool turns or attachment files.
    /// The owning context handles already loaded, unsaved text before requesting stored content.
    /// </summary>
    public async Task<string> ReadUserTextAsync(Guid chatId, Guid nodeId, ChatMessageKind kind, CancellationToken cancellationToken = default)
    {
        if (kind is not (ChatMessageKind.User or ChatMessageKind.UserStrategy))
        {
            throw new ArgumentException("Only ordinary or strategy user messages supply retained user text.", nameof(kind));
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var payload = await db.Nodes
            .AsNoTracking()
            .Where(row => row.ChatContextId == chatId && row.Id == nodeId)
            .Select(row => row.Payload)
            .SingleAsync(cancellationToken);

        var reader = new MessagePackReader(payload);
        if (reader.ReadArrayHeader() != 2 || (ChatMessageKind)reader.ReadInt32() != kind || reader.ReadArrayHeader() < 1)
        {
            throw new InvalidDataException("The retained user payload does not match its topology.");
        }

        // Ordinary and strategy user messages share Content at key 0. Covered attachments and
        // strategy configuration are irrelevant to this text-only read and stay unmaterialized.
        return reader.ReadString() ?? string.Empty;
    }

    private static async Task<(ChatNodeTopology[] Main, StoredSubagent[] Subagents)> ReadTopologyAsync(
        ChatV2DbContext db,
        Guid chatId,
        CancellationToken cancellationToken,
        bool isRemote = false)
    {
        var rows = db.Nodes.AsNoTracking().Where(row => row.ChatContextId == chatId);
        var topology = await rows
            .Select(row => new ChatNodeTopology(
                row.Id,
                row.ParentId,
                row.TurnId,
                row.ChoiceChildId,
                row.MessageKind,
                row.SummaryThroughNodeId,
                row.CreatedAt,
                row.UpdatedAt))
            .ToArrayAsync(cancellationToken);
        if (!isRemote && !topology.AsValueEnumerable().Any(row => row.MessageKind == ChatMessageKind.SubagentRoot))
        {
            return (topology, []);
        }

        var (main, children) = PartitionTopology(topology);
        if (children.Length == 0) return (main, []);

        // Only boundary payloads carry titles. Never read tool or assistant bodies here.
        var markers = await rows
            .Where(row => row.MessageKind == ChatMessageKind.SubagentRoot)
            .Select(row => new { row.Id, row.Payload })
            .ToDictionaryAsync(row => row.Id, row => row.Payload, cancellationToken);
        var subagents = new StoredSubagent[children.Length];
        for (var index = 0; index < children.Length; index++)
        {
            var nodes = children[index];
            var root = nodes[0];
            if (MessagePackSerializer.Deserialize<ChatMessage>(markers[root.Id], cancellationToken: cancellationToken)
                is not SubagentRootChatMessage marker)
            {
                throw new InvalidDataException("Missing subagent root metadata.");
            }

            var metadata = new ChatMetadata(root.Id, root.CreatedAt, root.UpdatedAt, marker.Topic)
            {
                SubagentSpawnNodeId = marker.SpawnNodeId
            };
            subagents[index] = new StoredSubagent(metadata, nodes);
        }

        return (main, subagents);
    }
}

internal readonly record struct StoredSubagent(ChatMetadata Metadata, ChatNodeTopology[] Nodes);
