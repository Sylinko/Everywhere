using System.Collections.Concurrent;
using System.Collections.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using MessagePack;

namespace Everywhere.Chat;

/// <summary>
/// Maintains the data of the chat, including a tree of <see cref="ChatMessageNode"/> and other metadata.
/// Durable choices and the effective reading path share nodes, but may differ after synchronization.
/// </summary>
[MessagePackObject(AllowPrivate = true)]
public sealed partial class ChatData : ObservableObject, IDisposable
{
    [Key(0)]
    public ChatMetadata Metadata { get; }

    /// <summary>
    /// Gets a snapshot of the current branch, including the hidden root node.
    /// Topology mutations publish a new reference snapshot. Reading never copies or loads bodies.
    /// Nodes and messages retain their canonical identities and remain mutable.
    /// </summary>
    [IgnoreMember]
    public IReadOnlyList<ChatMessageNode> SelectedNodes => Volatile.Read(ref _selectedNodes);

    /// <summary>
    /// Backing store for MessagePack (de)serialization: nodes are persisted as a collection, and linked by Ids.
    /// </summary>
    [Key(1)]
    private ICollection<ChatMessageNode> MessageNodes => _messageNodeMap.Values;

    /// <summary>
    /// Gets the topology root. It is not a user turn and has no turn membership.
    /// </summary>
    [Key(2)]
    public ChatMessageNode RootNode { get; }

    // Stored alongside this conversation, never in its navigable node map or embedded payload.
    [IgnoreMember]
    internal IReadOnlyDictionary<Guid, ChatData> Subagents => Volatile.Read(ref _subagents);

    [IgnoreMember]
    internal bool IsSubagent { get; private set; }

    // The serial writer publishes a new snapshot for readers of existing tool cards.
    [IgnoreMember] private ImmutableDictionary<Guid, ChatData> _subagents = ImmutableDictionary<Guid, ChatData>.Empty;

    /// <summary>
    /// Map of all message nodes by their ID. This allows for quick access to any node in the data.
    /// This map excludes the root node; both legacy empty and newer nonempty root IDs are supported.
    /// </summary>
    // One runtime writer, concurrent UI lookups. Published branch arrays carry traversal order.
    [IgnoreMember] private readonly ConcurrentDictionary<Guid, ChatMessageNode> _messageNodeMap = new();

    /// <summary>
    /// Nodes on the currently selected branch. [0] is always the root node.
    /// </summary>
    [IgnoreMember] private IReadOnlyList<ChatMessageNode> _selectedNodes;

    /// <summary>
    /// Gets whether this data has released its message resources.
    /// </summary>
    [IgnoreMember]
    public bool IsDisposed => Volatile.Read(ref _isDisposed);

    [IgnoreMember] private bool _isDisposed;

    /// <summary>
    /// Rebuilds the runtime tree from existing nodes without marking them for insertion.
    /// Used when loading stored topology or deserializing a conversation.
    /// </summary>
    [SerializationConstructor]
    public ChatData(ChatMetadata metadata, ICollection<ChatMessageNode> messageNodes, ChatMessageNode rootNode)
    {
        Metadata = metadata;
        _messageNodeMap.AddRange(messageNodes.Select(v => new KeyValuePair<Guid, ChatMessageNode>(v.Id, v)));
        RootNode = rootNode;
        _selectedNodes = [rootNode];

        foreach (var node in messageNodes.Append(rootNode))
        {
            node.Data = this;
            node.SortChildren();
            foreach (var childId in node.Children) _messageNodeMap[childId].Parent = node;
        }

        if (_messageNodeMap.ContainsKey(Guid.Empty))
            throw new InvalidOperationException("Message nodes cannot contain a node with an empty ID.");

        InitializeTurns();
        UpdateBranchAfter(0, rootNode);
    }

    /// <summary>
    /// Creates a new conversation with a UUIDv7 identity.
    /// </summary>
    public ChatData() : this(new ChatMetadata(Guid.CreateVersion7(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null))
    {
    }

    /// <summary>
    /// Creates a new message tree for the supplied conversation identity. Its root is pending
    /// insertion with the first message; the root alone does not count as chat history.
    /// </summary>
    public ChatData(ChatMetadata metadata)
    {
        Metadata = metadata;
        RootNode = new ChatMessageNode(Guid.CreateVersion7().SetVersion(0), new RootChatMessage())
        {
            Data = this
        };
        _selectedNodes = [RootNode];
        PersistenceDirtyState.Mark(RootNode, ChatNodeChangeKind.All);
    }

    internal static ChatData NewSubagent(string topic, Guid? spawnNodeId)
    {
        var id = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var metadata = new ChatMetadata(id, now, now, null) { SubagentSpawnNodeId = spawnNodeId };
        metadata.Rename(topic);
        var child = new ChatData(metadata, [], new ChatMessageNode(id, new RootChatMessage())) { IsSubagent = true };
        child.PersistenceDirtyState.Mark(child.RootNode, ChatNodeChangeKind.All);
        return child;
    }

    internal bool IsSubagentOnCurrentBranch(ChatData child)
    {
        return child.Metadata.SubagentSpawnNodeId is { } id && SelectedNodes.Contains(FindNode(id));
    }

    internal void AttachSubagent(ChatData child)
    {
        child.IsSubagent = true;
        child.Metadata.DurableChanged += HandleSubagentChanged;
        Volatile.Write(ref _subagents, _subagents.Add(child.Metadata.Id, child));
    }

    private void HandleSubagentChanged(object? sender, ChatMetadataField? field)
    {
        // Queue a save of the physical graph without dirtying the original tool call.
        if (field == ChatMetadataFields.Topic && sender is ChatMetadata metadata)
        {
            var child = _subagents[metadata.Id];
            child.PersistenceDirtyState.Mark(child.RootNode, ChatNodeChangeKind.Payload);
        }

        Metadata.Touch();
    }

    /// <summary>
    /// Create a new branch on the specified sibling node by inserting a new message at that position.
    /// Turn starts create a new turn branch; in-turn siblings remain in the parent turn.
    /// </summary>
    public ChatMessageNode CreateBranchOn(ChatMessageNode siblingNode, ChatMessage chatMessage)
    {
        VerifyOwnedNode(siblingNode);
        var parent = siblingNode.Parent ?? throw new InvalidOperationException("The root has no siblings.");
        var shouldSelectChild = ReferenceEquals(GetCurrentChild(parent), siblingNode);
        if (shouldSelectChild && SelectedNodes.Contains(siblingNode))
        {
            RecordPathChoices(parent);
        }

        return siblingNode.IsTurnStart ?
            StartTurn(parent, chatMessage, shouldSelectChild) :
            Append(parent, chatMessage, shouldSelectChild);
    }

    /// <summary>
    /// Starts a new turn at the end of the displayed branch.
    /// </summary>
    public ChatMessageNode StartTurn(ChatMessage message)
    {
        var parent = SelectedNodes[^1];
        RecordPathChoices(parent);
        return StartTurn(parent, message);
    }

    /// <summary>
    /// Appends an in-turn or auxiliary message at the end of the displayed branch without starting a new turn.
    /// </summary>
    public ChatMessageNode Append(ChatMessage message)
    {
        var parent = SelectedNodes[^1];
        RecordPathChoices(parent);
        return Append(parent, message);
    }

    /// <summary>
    /// Gets all nodes in the chat data in all branches, including the root node.
    /// </summary>
    /// <returns></returns>
    public IEnumerable<ChatMessageNode> GetAllNodes()
    {
        var nodes = _messageNodeMap.Values;
        var results = new ChatMessageNode[nodes.Count + 1];
        results[0] = RootNode;
        nodes.CopyTo(results, 1);
        return results;
    }

    internal void NotifyNodeChanged(ChatMessageNode node, ChatNodeChangeKind kind, bool shouldInvalidatePresentation = true)
    {
        if (kind != ChatNodeChangeKind.None)
        {
            PersistenceDirtyState.Mark(node, kind);
            NotifyDurableChanged();
        }

        // Text and detail consumers observe their own sources. Saving/syncing a mutation does
        // not imply that chronological grouping or the owning turn's aggregates changed.
        if (!shouldInvalidatePresentation)
        {
            return;
        }

        if (node.Turn is { } turn)
        {
            turn.Invalidate();
        }
        else
        {
            AuxiliaryInvalidated?.Invoke(this, EventArgs.Empty);
        }
    }

    private void InvalidateChildTurn(ChatMessageNode node)
    {
        // A user row's selector describes its parent's children, which may belong to the
        // preceding turn (or the root). Refresh that row even when the selected path is unchanged.
        if (GetCurrentChild(node)?.Turn is { } childTurn &&
            !ReferenceEquals(childTurn, node.Turn))
        {
            childTurn.Invalidate();
        }
    }

    private void NotifyDurableChanged()
    {
        Metadata.Touch();
        DurableChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Rebuilds the current branch from the specified node forward.
    /// </summary>
    private void UpdateBranchAfterNode(ChatMessageNode node)
    {
        var nodes = SelectedNodes;
        for (var index = 0; index < nodes.Count; index++)
        {
            if (ReferenceEquals(nodes[index], node))
            {
                UpdateBranchAfter(index, node);
                return;
            }
        }
    }

    private void UpdateBranchAfter(int index, ChatMessageNode node)
    {
        var selected = SelectedNodes.Take(index + 1).ToList();
        while (node.ChosenChild is { } child)
        {
            selected.Add(child);
            node = child;
        }

        PublishPath(selected);
    }

    // Opening a previous subagent call ends at that turn even if newer descendants exist.
    // Only starting work on this path should record a new set of durable choices.
    internal void ShowPathTo(ChatMessageNode endpoint) => PublishPath(GetPathTo(endpoint));

    private void PublishPath(IReadOnlyList<ChatMessageNode> selected)
    {
        // Derive every visible turn from this same path, including retained prefixes within a turn.
        foreach (var group in selected.Where(candidate => candidate.Turn is not null).GroupBy(candidate => candidate.Turn))
        {
            group.Key?.SetSelectedNodes(group.ToArray());
        }
        if (SelectedNodes.SequenceEqual(selected))
        {
            OnPropertyChanged(nameof(HasSyncedBranchUpdate));
            return;
        }

        var snapshot = selected.ToArray();
        Volatile.Write(ref _selectedNodes, snapshot);
        OnPropertyChanged(nameof(HasSyncedBranchUpdate));
        PublishCurrentTurns(snapshot);
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        foreach (var child in _subagents.Values)
        {
            child.Metadata.DurableChanged -= HandleSubagentChanged;
            child.Dispose();
        }

        foreach (var node in _messageNodeMap.Values)
        {
            node.Dispose();
        }

        RootNode.Dispose();
    }
}
