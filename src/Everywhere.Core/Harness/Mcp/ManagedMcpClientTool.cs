using System.Globalization;
using System.Text.Json;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Common;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Everywhere.Harness.Mcp;

/// <summary>
/// An <see cref="AIFunction"/> wrapper around <see cref="McpClientTool"/> that intercepts invocations,
/// detects session expiry errors, silently reconnects and retries, and forwards live progress to the UI.
/// </summary>
public sealed class ManagedMcpClientTool : AIFunction
{
    private const int ProgressThrottleMilliseconds = 150;

    public override string Name { get; }

    public override string Description => ProtocolTool.Description ?? string.Empty;

    public override JsonElement JsonSchema => ProtocolTool.InputSchema;

    public override JsonElement? ReturnJsonSchema => ProtocolTool.OutputSchema;

    internal Tool ProtocolTool { get; }

    private readonly ManagedMcpClient _managedClient;

    internal ManagedMcpClientTool(Tool protocolTool, ManagedMcpClient managedClient, string escapedName)
    {
        ProtocolTool = protocolTool;
        _managedClient = managedClient;
        Name = escapedName;
    }

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        if (arguments.Services?.GetService(typeof(IChatPluginUserInterface)) is not IChatPluginUserInterface userInterface)
        {
            return await _managedClient.CallToolAsync(ProtocolTool.Name, arguments, cancellationToken).ConfigureAwait(false);
        }

        var relay = new ProgressRelay(userInterface);
        try
        {
            return await _managedClient
                .CallToolAsync(ProtocolTool.Name, arguments, relay.ConnectionProgress, relay.ToolProgress, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            await relay.CompleteAsync().ConfigureAwait(false);
        }
    }

    internal static string? FormatProgressPreview(ProgressNotificationValue value)
    {
        var message = string.IsNullOrWhiteSpace(value.Message)
            ? null
            : ToolCallPresentationFormatter.NormalizeSingleLine(value.Message, ToolCallPresentationFormatter.MaxPreviewLength);

        if (value.Total is > 0 and var total)
        {
            var ratio = Math.Clamp(value.Progress / total, 0f, 1f);
            var percentage = $"{ratio * 100f:0}%";
            if (string.IsNullOrEmpty(message))
            {
                return percentage;
            }

            var combined = $"{message} ({percentage})";
            return ToolCallPresentationFormatter.NormalizeSingleLine(combined, ToolCallPresentationFormatter.MaxPreviewLength);
        }

        if (!string.IsNullOrEmpty(message))
        {
            return message;
        }

        return value.Progress > 0
            ? value.Progress.ToString("0.##", CultureInfo.InvariantCulture)
            : null;
    }

    private sealed class ProgressRelay
    {
        public IProgress<IDynamicLocaleKey> ConnectionProgress { get; }

        public IProgress<ProgressNotificationValue> ToolProgress { get; }

        private readonly IChatPluginUserInterface _userInterface;
        private int _hasPublishedTransientPreview;
        private int _isCompleted;
        private long _lastProgressTick;

        public ProgressRelay(IChatPluginUserInterface userInterface)
        {
            _userInterface = userInterface;
            ConnectionProgress = new SynchronousProgress<IDynamicLocaleKey>(ReportConnection);
            ToolProgress = new SynchronousProgress<ProgressNotificationValue>(ReportTool);
        }

        private void ReportConnection(IDynamicLocaleKey key)
        {
            if (Volatile.Read(ref _isCompleted) != 0)
            {
                return;
            }

            Volatile.Write(ref _hasPublishedTransientPreview, 1);
            _userInterface.SetActivityPreviewAsync(new ChatPluginTextActivityPreview(key))
                .Detach(IExceptionHandler.DangerouslyIgnoreAllException);
        }

        private void ReportTool(ProgressNotificationValue value)
        {
            if (Volatile.Read(ref _isCompleted) != 0)
            {
                return;
            }

            if (FormatProgressPreview(value) is not { Length: > 0 } text)
            {
                return;
            }

            var now = Environment.TickCount64;
            var previous = Volatile.Read(ref _lastProgressTick);
            if (previous != 0 && now - previous < ProgressThrottleMilliseconds)
            {
                return;
            }

            Volatile.Write(ref _lastProgressTick, now);
            Volatile.Write(ref _hasPublishedTransientPreview, 1);
            _userInterface.SetActivityPreviewAsync(new ChatPluginTextActivityPreview(new DirectLocaleKey(text)))
                .Detach(IExceptionHandler.DangerouslyIgnoreAllException);
        }

        public async ValueTask CompleteAsync()
        {
            Volatile.Write(ref _isCompleted, 1);
            if (Volatile.Read(ref _hasPublishedTransientPreview) == 0)
            {
                return;
            }

            try
            {
                await _userInterface.SetActivityPreviewAsync(null).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Ignore cleanup failures if the chat context has already been disposed or canceled.
            }
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
