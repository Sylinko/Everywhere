using Everywhere.Chat;
using Everywhere.Database;
using Everywhere.Serialization;

namespace Everywhere.Storage;

/// <summary>
/// Detached values for one SQLite transaction. Capture runs in the owning root's execution domain;
/// storage never reads a live message while awaiting I/O.
/// </summary>
public sealed record ChatWriteBatch(ChatMetadataWrite Metadata, IReadOnlyList<ChatNodeWrite> Nodes)
{
    /// <summary>
    /// Signed-in account when this chat was queued for retention, not when a delayed write runs.
    /// </summary>
    public string? LocalAccountId { get; init; }

    /// <summary>
    /// Captured local input committed with this graph, independently of synchronization fields.
    /// First persistence transfers the new-chat slot in this same transaction.
    /// </summary>
    public ChatInputWrite? LocalInput { get; init; }

    /// <summary>
    /// Captures payloads, topology, and the exact revisions they acknowledge together.
    /// Child nodes share the physical batch, but each conversation acknowledges its own revisions.
    /// </summary>
    public static CapturedChatWrite Capture(ChatData data)
    {
        var pending = data.PersistenceDirtyState.Capture();
        var nodes = new List<ChatNodeWrite>(pending.Count);
        CaptureNodes(data, pending, nodes, null);
        var metadata = ChatMetadataWrite.Capture(data.Metadata, out var metadataChanges);
        var capture = new CapturedChatWrite(new ChatWriteBatch(metadata, nodes), pending, metadataChanges);
        foreach (var child in data.Subagents.Values)
        {
            if (!child.PersistenceDirtyState.HasChanges) continue;

            var changes = child.PersistenceDirtyState.Capture();
            CaptureNodes(child, changes, nodes, data.RootNode.Id);
            capture.TrackSubagent(child, changes);
        }

        return capture;
    }

    private static void CaptureNodes(
        ChatData data,
        IReadOnlyList<DirtyChatNode> pending,
        List<ChatNodeWrite> nodes,
        Guid? ownerRootId)
    {
        foreach (var change in pending)
        {
            var node = change.Node;
            var isSubagentRoot = ownerRootId.HasValue && node == data.RootNode;
            var topology = new ChatNodeTopology(
                node.Id,
                node.Parent?.Id ?? ownerRootId,
                node.Turn?.Id,
                node.ChoiceChildId,
                isSubagentRoot ? ChatMessageKind.SubagentRoot : node.MessageKind,
                node.SummaryThroughNodeId,
                isSubagentRoot ? data.Metadata.DateCreated : node.CreatedAt,
                node.DateModified);
            if ((change.Kind & (ChatNodeChangeKind.Insert | ChatNodeChangeKind.Payload)) == 0)
            {
                nodes.Add(new ChatNodeWrite(topology, change.Kind, null, []));
                continue;
            }

            var capture = ChatPayloadCapture.Capture(isSubagentRoot
                ? new SubagentRootChatMessage(data.Metadata.Topic, data.Metadata.DateCreated, data.Metadata.SubagentSpawnNodeId)
                : node.Message);
            var summaryThrough = capture.SummaryThroughNodeId == Guid.Empty ? data.RootNode.Id : capture.SummaryThroughNodeId;
            var files = capture.Files
                .AsValueEnumerable()
                .DistinctBy(file => file.Sha256)
                .Select(file => new ChatBlobWrite(file.Sha256, file.FilePath, file.MimeType))
                .ToArray();
            nodes.Add(new ChatNodeWrite(topology with { SummaryThroughNodeId = summaryThrough }, change.Kind, capture.Payload, files));
        }
    }
}

/// <summary>
/// Captured metadata fields written by ordinary saves. Archive state has its own explicit operation.
/// </summary>
public sealed record ChatMetadataWrite(
    ChatV2Entity Snapshot,
    IReadOnlyList<ChatMetadataField> ChangedFields,
    bool ShouldWriteRetention)
{
    /// <summary>
    /// Whether the local-only preferred custom assistant ID was edited and must be persisted.
    /// </summary>
    public bool ShouldWriteCustomAssistant { get; init; }

    /// <summary>
    /// Captures the current metadata without retaining its observable object.
    /// </summary>
    public static ChatMetadataWrite Capture(ChatMetadata metadata, out ChatMetadataChange changes)
    {
        changes = metadata.CaptureChanges();
        return new ChatMetadataWrite(
            ChatMetadataMapper.Capture(metadata),
            changes.FieldRevisions.Keys.ToArray(),
            changes.RetentionRevision != 0)
        {
            ShouldWriteCustomAssistant = changes.CustomAssistantRevision != 0
        };
    }
}

/// <summary>
/// A node's frozen relationships and optional replacement payload.
/// </summary>
public sealed record ChatNodeWrite(
    ChatNodeTopology Topology,
    ChatNodeChangeKind Kind,
    byte[]? Payload,
    IReadOnlyList<ChatBlobWrite> Files);

/// <summary>
/// A captured blob reference. Inspecting local file metadata is storage I/O, outside the execution domain.
/// </summary>
public sealed record ChatBlobWrite(string Sha256, string LocalPath, string MimeType);

/// <summary>
/// Detached local input and attachment references, using the existing local file persistence contract.
/// </summary>
public sealed record ChatInputWrite(byte[]? Payload, IReadOnlyList<ChatBlobWrite> Files)
{
    /// <summary>
    /// This input owns the single unsent new-chat slot until its conversation is persisted.
    /// The flag does not apply to standalone selection messages.
    /// </summary>
    public bool IsNewChatDraft { get; init; }

    /// <summary>
    /// Captures UI-owned input and pending queue items before asynchronous storage starts.
    /// </summary>
    public static ChatInputWrite Capture(ChatInputState input, ChatPendingInputQueue? pendingInputs = null)
    {
        var files = input.Draft.AttachmentsSource.Items
            .AsValueEnumerable()
            .Concat(input.Edit?.Draft.AttachmentsSource.Items ?? [])
            .OfType<FileAttachment>()
            .Concat(pendingInputs?.CaptureFileAttachments() ?? [])
            .DistinctBy(file => file.Sha256)
            .Select(file => new ChatBlobWrite(file.Sha256, file.FilePath, file.MimeType))
            .ToArray();
        return new ChatInputWrite(input.Capture(pendingInputs?.CaptureSnapshots()), files);
    }
}

/// <summary>
/// A detached save and the exact revisions that a successful commit acknowledges.
/// </summary>
public sealed record CapturedChatWrite(ChatWriteBatch Batch, IReadOnlyList<DirtyChatNode> Changes, ChatMetadataChange MetadataChanges)
{
    private List<(ChatData Data, IReadOnlyList<DirtyChatNode> Changes, ChatMetadataChange Metadata)>? _subagents;

    internal void TrackSubagent(ChatData data, IReadOnlyList<DirtyChatNode> changes)
    {
        (_subagents ??= []).Add((data, changes, data.Metadata.CaptureChanges()));
    }

    internal void Acknowledge(ChatData data)
    {
        data.PersistenceDirtyState.Acknowledge(Changes);
        data.Metadata.Acknowledge(MetadataChanges);
        if (_subagents is null) return;

        foreach (var child in _subagents)
        {
            child.Data.PersistenceDirtyState.Acknowledge(child.Changes);
            child.Data.Metadata.Acknowledge(child.Metadata);
        }
    }
}
