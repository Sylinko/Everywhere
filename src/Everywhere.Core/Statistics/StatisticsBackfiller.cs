using System.Security.Cryptography;
using System.Text;
using Everywhere.Chat;
using Everywhere.Common;
using Everywhere.Common.Notification;
using Everywhere.Database;
using Everywhere.Statistics.Database;
using Everywhere.Storage;
using MessagePack;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Everywhere.Statistics;

/// <summary>
/// Applies pending migrations for the statistics database during application startup.
/// </summary>
public sealed class StatisticsDbInitializer(
    IDbContextFactory<StatisticsDbContext> dbFactory,
    ILogger<StatisticsDbInitializer> logger
) : IAsyncInitializer
{
    #region IAsyncInitializer

    /// <inheritdoc />
    static AsyncInitializerIndex IAsyncInitializer.Index => AsyncInitializerIndex.Database;

    /// <summary>
    /// Initializes the statistics database schema.
    /// </summary>
    async Task IAsyncInitializer.InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        logger.LogInformation("Initializing statistics database...");

        await SqliteDatabaseMigrator.ExecuteWithExclusiveMigrationAsync(
                dbFactory,
                logger,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        logger.LogInformation("Statistics database initialized.");
    }

    #endregion
}

/// <summary>
/// Performs the first-run historical import from chat storage into the statistics database.
/// </summary>
/// <remarks>
/// The backfill is intentionally lossy: it can recover topics, turns, stored assistant usage, and historical tool-call counts,
/// but old title-generation and visual context details are only reliable for new events.
/// </remarks>
public sealed class StatisticsBackfiller(
    IDbContextFactory<ChatV2DbContext> chatDbFactory,
    IDbContextFactory<StatisticsDbContext> statisticsDbFactory,
    ILogger<StatisticsBackfiller> logger,
    INotificationPublisher<StatisticsBackfiller> notificationPublisher
) : IAsyncInitializer
{
    private const string BackfillVersionKey = "BackfillVersion";
    private const string BackfillCompletedAtKey = "BackfillCompletedAt";
    private const string CurrentBackfillVersion = "1";

    #region IAsyncInitializer

    /// <inheritdoc />
    static AsyncInitializerIndex IAsyncInitializer.Index => AsyncInitializerIndex.Database + 1;

    /// <summary>
    /// Starts backfill in the background after database initialization.
    /// </summary>
    Task IAsyncInitializer.InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task.Run(() => BackfillAsync(cancellationToken), cancellationToken).Detach(logger.ToExceptionHandler());
        return Task.CompletedTask;
    }

    #endregion

    internal async Task BackfillAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var statisticsDb = await statisticsDbFactory.CreateDbContextAsync(cancellationToken);
            var version = await statisticsDb.Metadata.AsNoTracking().FirstOrDefaultAsync(x => x.Key == BackfillVersionKey, cancellationToken);
            if (version?.Value == CurrentBackfillVersion) return;

            await using var chatDb = await chatDbFactory.CreateDbContextAsync(cancellationToken);
            var chats = await chatDb.Chats.AsNoTracking().ToListAsync(cancellationToken);
            foreach (var chat in chats)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await BackfillTopicAsync(statisticsDb, chat, cancellationToken);
                await BackfillChatNodesAsync(statisticsDb, chatDb, chat, cancellationToken);
            }

            await UpsertMetadataAsync(statisticsDb, BackfillVersionKey, CurrentBackfillVersion, cancellationToken);
            await UpsertMetadataAsync(statisticsDb, BackfillCompletedAtKey, DateTimeOffset.UtcNow.ToString("O"), cancellationToken);
            await statisticsDb.SaveChangesAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            notificationPublisher.Push(
                "history_backfilled",
                new DynamicLocaleKey(LocaleKey.HomeNotification_StatisticsBackfilled),
                canDismiss: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Application shutdown interrupts backfill without reporting a failure.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Statistics backfill failed.");
        }
    }

    private async static Task BackfillTopicAsync(
        StatisticsDbContext statisticsDb,
        ChatV2Entity chat,
        CancellationToken cancellationToken)
    {
        var device = await EnsureDeviceAsync(statisticsDb, cancellationToken);
        var exists = await statisticsDb.TopicEvents.AnyAsync(x => x.DeviceId == device.Id && x.ChatContextId == chat.Id, cancellationToken);
        if (exists) return;

        statisticsDb.TopicEvents.Add(
            new TopicEventEntity
            {
                Id = Guid.CreateVersion7(),
                DeviceId = device.Id,
                ChatContextId = chat.Id,
                Topic = chat.Topic.SafeSubstring(0, 64),
                CreatedAt = chat.CreatedAt
            });
    }

    private async Task BackfillChatNodesAsync(
        StatisticsDbContext statisticsDb,
        ChatV2DbContext chatDb,
        ChatV2Entity chat,
        CancellationToken cancellationToken)
    {
        var device = await EnsureDeviceAsync(statisticsDb, cancellationToken);
        var rows = await chatDb.Nodes.AsNoTracking().Where(x => x.ChatContextId == chat.Id).ToListAsync(cancellationToken);
        if (rows.Exists(row => row.MessageKind == ChatMessageKind.SubagentRoot))
        {
            // Keep the same scope as embedded subagents: their prompts are not user sends.
            var topology = rows.AsValueEnumerable().Select(row => new ChatNodeTopology(
                row.Id,
                row.ParentId,
                row.TurnId,
                row.ChoiceChildId,
                row.MessageKind,
                row.SummaryThroughNodeId,
                row.CreatedAt,
                row.UpdatedAt)).ToArray();
            var mainIds = ChatTurnStorage.PartitionTopology(topology).Main.AsValueEnumerable().Select(row => row.Id).ToHashSet();
            rows.RemoveAll(row => !mainIds.Contains(row.Id));
        }

        var rowsById = rows.AsValueEnumerable().ToDictionary(x => x.Id);
        var toolMessages = new List<(int SpanIndex, int MessageIndex, FunctionCallChatMessage Message)>();

        foreach (var assistantRow in rows.Where(x => x.MessageKind == ChatMessageKind.Assistant))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AssistantChatMessage? assistantMessage;
            try
            {
                assistantMessage = MessagePackSerializer.Deserialize<ChatMessage>(assistantRow.Payload) as AssistantChatMessage;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Failed to deserialize assistant node {NodeId} during statistics backfill.", assistantRow.Id);
                continue;
            }

            if (assistantMessage is null) continue;
            using var ownedMessage = assistantMessage;

            Guid? turnId = null;
            if (assistantRow.TurnId is { } userNodeId && rowsById.TryGetValue(userNodeId, out var userRow))
            {
                turnId = Guid.CreateVersion7();
                statisticsDb.TurnEvents.Add(
                    new TurnEventEntity
                    {
                        Id = turnId.Value,
                        DeviceId = device.Id,
                        ChatContextId = chat.Id,
                        UserChatNodeId = userRow.Id,
                        AssistantChatNodeId = assistantRow.Id,
                        Kind = StatisticsTurnKind.Send,
                        CreatedAt = assistantRow.CreatedAt
                    });
            }

            var usageDetails = assistantMessage.UsageDetails;
            if (usageDetails is { TotalTokenCount: > 0 } or { InputTokenCount: > 0 } or { OutputTokenCount: > 0 })
            {
                statisticsDb.ModelInvocationEvents.Add(
                    new ModelInvocationEventEntity
                    {
                        Id = Guid.CreateVersion7(),
                        DeviceId = device.Id,
                        TurnEventId = turnId,
                        ChatContextId = chat.Id,
                        AssistantChatNodeId = assistantRow.Id,
                        Purpose = StatisticsModelInvocationPurpose.Backfill,
                        StartedAt = assistantMessage.CreatedAt,
                        FinishedAt = assistantMessage.FinishedAt == default ? assistantRow.UpdatedAt : assistantMessage.FinishedAt,
                        IsSuccess = assistantMessage.ErrorMessageKey is null,
                        InputTokenCount = usageDetails.InputTokenCount,
                        CachedInputTokenCount = usageDetails.CachedInputTokenCount,
                        OutputTokenCount = usageDetails.OutputTokenCount,
                        ReasoningTokenCount = usageDetails.ReasoningTokenCount,
                        TotalTokenCount = usageDetails.TotalTokenCount,
                        GenerationSeconds = usageDetails.TotalGenerationSeconds
                    });
            }

            toolMessages.Clear();
            var spans = assistantMessage.Items;
            for (var spanIndex = 0; spanIndex < spans.Count; spanIndex++)
            {
                if (spans[spanIndex] is not AssistantChatMessageFunctionCallSpan span)
                {
                    continue;
                }

                toolMessages.AddRange(span.Items.Select((tool, index) => (spanIndex, messageIndex: index, tool)));
            }

            foreach (var (spanIndex, messageIndex, toolMessage) in toolMessages)
            {
                var calls = toolMessage.Calls;
                for (var index = 0; index < calls.Length; index++)
                {
                    var call = calls[index];
                    var id = CreateBackfillToolInvocationId(assistantRow.Id, spanIndex, messageIndex, index, call.Id);
                    if (await statisticsDb.ToolInvocationEvents.AnyAsync(x => x.Id == id, cancellationToken)) continue;

                    // Exceptions were never serialized; this is the durable tool error indicator.
                    var isError = toolMessage.ErrorMessageKey is not null;
                    statisticsDb.ToolInvocationEvents.Add(
                        new ToolInvocationEventEntity
                        {
                            Id = id,
                            DeviceId = device.Id,
                            ChatContextId = chat.Id,
                            FunctionName = call.FunctionName.SafeSubstring(0, 255),
                            Status = isError ?
                                StatisticsToolInvocationStatus.Error :
                                StatisticsToolInvocationStatus.Success,
                            StartedAt = toolMessage.CreatedAt == default ? assistantRow.CreatedAt : toolMessage.CreatedAt,
                            FinishedAt = toolMessage.FinishedAt == default ? assistantRow.UpdatedAt : toolMessage.FinishedAt
                        });
                }
            }
        }
    }

    private static Guid CreateBackfillToolInvocationId(
        Guid assistantRowId,
        int spanIndex,
        int messageIndex,
        int callIndex,
        string? callId)
    {
        var input = $"{assistantRowId:N}:{spanIndex}:{messageIndex}:{callIndex}:{callId}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return new Guid(hash[..16]);
    }

    private static async Task<DeviceEntity> EnsureDeviceAsync(StatisticsDbContext statisticsDb, CancellationToken cancellationToken)
    {
        var deviceGuid = RuntimeConstants.DeviceId.SafeSubstring(0, 36);
        var device = await statisticsDb.Devices.FirstOrDefaultAsync(x => x.DeviceGuid == deviceGuid, cancellationToken);
        if (device is not null) return device;

        var now = DateTimeOffset.UtcNow;
        device = new DeviceEntity
        {
            DeviceGuid = deviceGuid,
            DisplayName = Environment.MachineName.SafeSubstring(0, 128),
            CreatedAt = now,
            LastSeenAt = now
        };
        statisticsDb.Devices.Add(device);
        await statisticsDb.SaveChangesAsync(cancellationToken);
        return device;
    }

    private static async Task UpsertMetadataAsync(
        StatisticsDbContext statisticsDb,
        string key,
        string value,
        CancellationToken cancellationToken)
    {
        var entity = await statisticsDb.Metadata.FirstOrDefaultAsync(x => x.Key == key, cancellationToken);
        if (entity is null)
        {
            statisticsDb.Metadata.Add(
                new StatisticsMetadataEntity
                {
                    Key = key.SafeSubstring(0, 64),
                    Value = value.SafeSubstring(0, 2048),
                    UpdatedAt = DateTimeOffset.UtcNow
                });
        }
        else
        {
            entity.Value = value.SafeSubstring(0, 2048);
            entity.UpdatedAt = DateTimeOffset.UtcNow;
        }
    }
}
