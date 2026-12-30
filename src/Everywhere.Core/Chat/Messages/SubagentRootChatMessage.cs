using MessagePack;
using ChatRole = Microsoft.Extensions.AI.ChatRole;

namespace Everywhere.Chat;

/// <summary>
/// Storage boundary between two conversations in the same sync graph. The node ID is
/// the agent ID. Each materialized conversation sees a normal RootChatMessage instead.
/// </summary>
[MessagePackObject(AllowPrivate = true, OnlyIncludeKeyedMembers = true)]
internal sealed partial class SubagentRootChatMessage(string? topic, DateTimeOffset createdAt, Guid? spawnNodeId) : ChatMessage
{
    public override ChatMessageKind Kind => ChatMessageKind.SubagentRoot;

    public override ChatRole Role => ChatRole.System;

    [Key(0)]
    public string? Topic { get; } = topic;

    [Key(1)]
    public override DateTimeOffset CreatedAt { get; } = createdAt;

    [Key(2)]
    public Guid? SpawnNodeId { get; } = spawnNodeId;

    public override ChatMessageState? Capture() => null;
}
