using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Avalonia.Controls;
using Everywhere.Modding.Abstractions;
using Tabler.Avalonia;
using MEAI = Microsoft.Extensions.AI;

namespace Everywhere.Chat;

/// <summary>
/// Reports registration or unloading of a mod attachment handler.
/// </summary>
public sealed class ModAttachmentRegistryChangedEventArgs(string typeId, bool isRegistered) : EventArgs
{
    /// <summary>
    /// Gets the namespaced attachment type identifier (<c>{modId}:{localTypeId}</c>).
    /// </summary>
    public string TypeId { get; } = typeId;

    /// <summary>
    /// Gets whether the handler is now registered (<see langword="true"/>) or was removed (<see langword="false"/>).
    /// </summary>
    public bool IsRegistered { get; } = isRegistered;
}

/// <summary>
/// Describes the UI host context when creating custom chip content for a <see cref="ModAttachment"/>.
/// </summary>
public readonly record struct ModAttachmentViewContext(bool IsReadOnly);

/// <summary>
/// Captures pre-send mutations requested by an <see cref="IModAttachmentHandler"/> so they can be
/// applied atomically inside the owning conversation's execution domain.
/// </summary>
public sealed class ModAttachmentPrepareContext(ChatContext chatContext, ModAttachment attachment)
{
    /// <summary>
    /// Gets the owning conversation runtime.
    /// </summary>
    public ChatContext ChatContext { get; } = chatContext;

    /// <summary>
    /// Gets the attachment being prepared.
    /// </summary>
    public ModAttachment Attachment { get; } = attachment;

    /// <summary>
    /// Gets whether any payload or fallback prompt update was queued.
    /// </summary>
    public bool HasChanges { get; private set; }

    private string? _payloadJson;
    private int? _payloadVersion;
    private string? _fallbackPrompt;
    private bool _hasPayloadUpdate;
    private bool _hasFallbackPromptUpdate;

    /// <summary>
    /// Queues an updated UTF-8 JSON payload (and optional schema version) for this attachment.
    /// Keep payloads compact and store large files or images via <c>IBlobStorage</c> or the mod's <c>DataDirectory</c>.
    /// </summary>
    public void UpdatePayload(string payloadJson, int? payloadVersion = null)
    {
        if (payloadVersion is { } version)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        }

        _payloadJson = string.IsNullOrEmpty(payloadJson) ? "{}" : payloadJson;
        _payloadVersion = payloadVersion;
        _hasPayloadUpdate = true;
        HasChanges = true;
    }

    /// <summary>
    /// Queues an updated model-facing fallback text snapshot for this attachment.
    /// </summary>
    public void SetFallbackPrompt(string? fallbackPrompt)
    {
        _fallbackPrompt = fallbackPrompt;
        _hasFallbackPromptUpdate = true;
        HasChanges = true;
    }

    internal void ApplyTo(ModAttachment attachment)
    {
        if (_hasPayloadUpdate)
        {
            attachment.PayloadJson = _payloadJson ?? "{}";
            if (_payloadVersion is { } version)
            {
                attachment.PayloadVersion = version;
            }
        }

        if (_hasFallbackPromptUpdate)
        {
            attachment.FallbackPrompt = _fallbackPrompt;
        }
    }
}

/// <summary>
/// Provides runtime behavior and optional UI content for a <see cref="ModAttachment"/> type.
/// </summary>
public interface IModAttachmentHandler
{
    /// <summary>
    /// Gets the mod-local attachment type identifier (non-empty, without whitespace or colons).
    /// The host prefixes it with the owning mod identifier to form <see cref="ModAttachment.TypeId"/>.
    /// </summary>
    string LocalTypeId { get; }

    /// <summary>
    /// Runs before the user message is sent to the model, allowing asynchronous content resolution
    /// and durable snapshot updates via <paramref name="context"/>.
    /// </summary>
    ValueTask PrepareAsync(ModAttachment attachment, ModAttachmentPrepareContext context, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    /// <summary>
    /// Appends model-facing content for this attachment when building provider request history.
    /// </summary>
    void BuildModelContent(ModAttachment attachment, IList<MEAI.AIContent> contents)
    {
        if (!string.IsNullOrWhiteSpace(attachment.FallbackPrompt))
        {
            contents.Add(new MEAI.TextContent(ModAttachment.FormatFallbackPrompt(attachment.TypeId, attachment.FallbackPrompt)));
        }
    }

    /// <summary>
    /// Returns a concise summary used for automatic title generation, tool approval facts, and tool result text.
    /// Returning <see langword="null"/> falls back to <see cref="ChatAttachment.HeaderKey"/>.
    /// </summary>
    string? GetSummaryText(ModAttachment attachment) => null;

    /// <summary>
    /// Creates an optional Avalonia control placed inside the host-owned attachment chip frame.
    /// Returning <see langword="null"/> renders the host fallback icon and header.
    /// </summary>
    Control? CreateContent(ModAttachment attachment, ModAttachmentViewContext viewContext) => null;
}

/// <summary>
/// Convenience base class that serializes and deserializes <typeparamref name="TPayload"/> as UTF-8 JSON.
/// Store only compact structured metadata or references in <typeparamref name="TPayload"/>; store large files
/// or images via <c>IBlobStorage</c> or the mod's <c>DataDirectory</c> and reference them here.
/// </summary>
public abstract class ModAttachmentHandler<TPayload> : IModAttachmentHandler
{
    /// <inheritdoc />
    public abstract string LocalTypeId { get; }

    /// <summary>
    /// Gets the schema version stamped onto newly created attachments.
    /// </summary>
    public virtual int CurrentPayloadVersion => 1;

    /// <summary>
    /// Gets the JSON serializer options used for <typeparamref name="TPayload"/>.
    /// </summary>
    protected virtual JsonSerializerOptions SerializerOptions => JsonSerializerOptions.Web;

    /// <summary>
    /// Creates a <see cref="ModAttachment"/> scoped to <paramref name="context"/> with the JSON-serialized payload.
    /// </summary>
    public ModAttachment Create(
        IModContext context,
        IDynamicLocaleKey headerKey,
        TablerIconKind icon,
        TPayload payload,
        string? fallbackPrompt = null,
        string? deduplicationKey = null,
        bool isEphemeralInDraft = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        var typeId = ModAttachmentRegistry.FormatTypeId(context.ModId, LocalTypeId);
        var payloadJson = JsonSerializer.Serialize(payload, SerializerOptions);
        return new ModAttachment(
            headerKey,
            typeId,
            icon,
            CurrentPayloadVersion,
            payloadJson,
            fallbackPrompt,
            deduplicationKey,
            isEphemeralInDraft);
    }

    /// <summary>
    /// Attempts to deserialize <see cref="ModAttachment.PayloadJson"/> into <typeparamref name="TPayload"/>.
    /// </summary>
    public bool TryReadPayload(ModAttachment attachment, [NotNullWhen(true)] out TPayload? payload)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        try
        {
            payload = JsonSerializer.Deserialize<TPayload>(attachment.PayloadJson, SerializerOptions);
            return payload is not null;
        }
        catch (JsonException)
        {
            payload = default;
            return false;
        }
    }

    /// <inheritdoc />
    public ValueTask PrepareAsync(ModAttachment attachment, ModAttachmentPrepareContext context, CancellationToken cancellationToken)
    {
        return TryReadPayload(attachment, out var payload)
            ? PrepareAsync(attachment, payload, context, cancellationToken)
            : ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public void BuildModelContent(ModAttachment attachment, IList<MEAI.AIContent> contents)
    {
        if (TryReadPayload(attachment, out var payload))
        {
            BuildModelContent(attachment, payload, contents);
            return;
        }

        if (!string.IsNullOrWhiteSpace(attachment.FallbackPrompt))
        {
            contents.Add(new MEAI.TextContent(ModAttachment.FormatFallbackPrompt(attachment.TypeId, attachment.FallbackPrompt)));
        }
    }

    /// <inheritdoc />
    public string? GetSummaryText(ModAttachment attachment) =>
        TryReadPayload(attachment, out var payload) ? GetSummaryText(attachment, payload) : null;

    /// <inheritdoc />
    public Control? CreateContent(ModAttachment attachment, ModAttachmentViewContext viewContext) =>
        TryReadPayload(attachment, out var payload) ? CreateContent(attachment, payload, viewContext) : null;

    /// <summary>
    /// Serializes <paramref name="payload"/> and queues a payload update on <paramref name="context"/>.
    /// </summary>
    protected void UpdatePayload(ModAttachmentPrepareContext context, TPayload payload, int? payloadVersion = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.UpdatePayload(JsonSerializer.Serialize(payload, SerializerOptions), payloadVersion ?? CurrentPayloadVersion);
    }

    /// <summary>
    /// Strongly typed overload of <see cref="PrepareAsync(ModAttachment, ModAttachmentPrepareContext, CancellationToken)"/>.
    /// </summary>
    protected virtual ValueTask PrepareAsync(
        ModAttachment attachment,
        TPayload payload,
        ModAttachmentPrepareContext context,
        CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    /// <summary>
    /// Strongly typed overload of <see cref="BuildModelContent(ModAttachment, IList{MEAI.AIContent})"/>.
    /// </summary>
    protected virtual void BuildModelContent(ModAttachment attachment, TPayload payload, IList<MEAI.AIContent> contents)
    {
        if (!string.IsNullOrWhiteSpace(attachment.FallbackPrompt))
        {
            contents.Add(new MEAI.TextContent(ModAttachment.FormatFallbackPrompt(attachment.TypeId, attachment.FallbackPrompt)));
        }
    }

    /// <summary>
    /// Strongly typed overload of <see cref="GetSummaryText(ModAttachment)"/>.
    /// </summary>
    protected virtual string? GetSummaryText(ModAttachment attachment, TPayload payload) => null;

    /// <summary>
    /// Strongly typed overload of <see cref="CreateContent(ModAttachment, ModAttachmentViewContext)"/>.
    /// </summary>
    protected virtual Control? CreateContent(
        ModAttachment attachment,
        TPayload payload,
        ModAttachmentViewContext viewContext) =>
        null;
}

/// <summary>
/// Manages mod-contributed <see cref="ModAttachment"/> handlers with hot-unload reversal notifications.
/// </summary>
public interface IModAttachmentRegistry
{
    /// <summary>
    /// Raised when a handler is registered or removed.
    /// </summary>
    event EventHandler<ModAttachmentRegistryChangedEventArgs>? Changed;

    /// <summary>
    /// Formats the namespaced type identifier (<c>{modId}:{localTypeId}</c>) for the given mod context and local ID.
    /// </summary>
    string GetTypeId(IModContext context, string localTypeId);

    /// <summary>
    /// Looks up the active handler for a namespaced <see cref="ModAttachment.TypeId"/>.
    /// </summary>
    bool TryGetHandler(string? typeId, [NotNullWhen(true)] out IModAttachmentHandler? handler);

    /// <summary>
    /// Registers a handler for the owning mod activation. Register the returned handle with
    /// <see cref="IModContext.Register(object)"/> so hot unload detaches views and removes the handler cleanly.
    /// </summary>
    IAsyncDisposable Register(IModContext context, IModAttachmentHandler handler);
}
