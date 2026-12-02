using System.Reactive.Linq;
using System.Text.Json.Serialization;
using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.AI;
using Everywhere.Chat.Permissions;
using Everywhere.Collections;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Harness;
using Everywhere.Utilities;
using KubaiIcons.Avalonia;
using Tabler.Avalonia;
using Microsoft.Extensions.Logging;

namespace Everywhere.Chat.Plugins;

/// <summary>
/// Specifies the encoding format of an in-memory <see cref="ChatPluginBeautifulIcon.EncodedImage"/> payload.
/// </summary>
public enum ChatPluginImageFormat
{
    /// <summary>
    /// Scalable Vector Graphics XML payload (UTF-8 encoded).
    /// </summary>
    Svg,

    /// <summary>
    /// Encoded raster image payload (for example PNG, WebP, JPEG, GIF, or ICO).
    /// </summary>
    Bitmap
}

/// <summary>
/// Represents a rich colored icon specification for a chat plugin.
/// </summary>
public abstract record ChatPluginBeautifulIcon
{
    private ChatPluginBeautifulIcon() { }

    /// <summary>
    /// Displays an encoded image payload (SVG or raster bitmap) decoded on the UI thread by the icon host.
    /// Low-resolution raster bitmaps are automatically rendered as a corner badge over the plugin's fallback icon.
    /// </summary>
    public sealed record EncodedImage(ChatPluginImageFormat Format, ReadOnlyMemory<byte> Data) : ChatPluginBeautifulIcon;

    /// <summary>
    /// Displays an image or SVG loaded asynchronously from an allowed URI or data URL.
    /// Low-resolution raster bitmaps are automatically rendered as a corner badge over the plugin's fallback icon.
    /// </summary>
    public sealed record AsyncImageSource(string Source) : ChatPluginBeautifulIcon;

    /// <summary>
    /// Displays a dynamic layered icon from <see cref="KubaiIcons.Avalonia"/> with an explicit accent color.
    /// </summary>
    public sealed record KubaiLayered(
        KubaiLayeredIconKind Kind,
        Color AccentColor,
        KubaiColorVariant ColorVariant = KubaiColorVariant.Color
    ) : ChatPluginBeautifulIcon;

    /// <summary>
    /// Reads all remaining bytes from <paramref name="stream"/> into a thread-agnostic <see cref="EncodedImage"/>.
    /// </summary>
    public static EncodedImage FromStream(Stream stream, ChatPluginImageFormat format)
    {
        if (stream.CanSeek)
        {
            var remaining = stream.Length - stream.Position;
            if (remaining <= 0)
            {
                return new EncodedImage(format, ReadOnlyMemory<byte>.Empty);
            }

            if (remaining > int.MaxValue)
            {
                throw new InvalidDataException("Plugin icon stream exceeds the maximum supported buffer size.");
            }

            var buffer = new byte[remaining];
            stream.ReadExactly(buffer);
            return new EncodedImage(format, buffer);
        }

        using var memoryStream = new MemoryStream();
        stream.CopyTo(memoryStream);
        return new EncodedImage(format, memoryStream.ToArray());
    }
}

/// <summary>
/// Base class for chat tool plugins in Everywhere.
/// </summary>
public abstract class ChatPlugin : ObservableObject, IChatPluginKey, IDisposable
{
    public string Name { get; }

    public abstract string Key { get; }

    [JsonIgnore]
    public abstract IDynamicLocaleKey HeaderKey { get; }

    [JsonIgnore]
    public abstract IDynamicLocaleKey DescriptionKey { get; }

    [JsonIgnore]
    public virtual TablerIconKind? Icon => null;

    /// <summary>
    /// Gets the rich icon specification for this plugin: an encoded image payload, an allowed async image URI or data URL,
    /// or a dynamic layered icon from <see cref="KubaiLayeredIconKind"/>.
    /// </summary>
    [JsonIgnore]
    public virtual ChatPluginBeautifulIcon? BeautifulIcon => null;

    /// <summary>
    /// Gets the list of warnings for this plugin to be displayed in the UI.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyBindableList<ChatPluginWarning> Warnings { get; }

    /// <summary>
    /// Gets the list of functions provided by this plugin for binding use in the UI.
    /// </summary>
    public abstract IReadOnlyBindableList<ChatFunction> Functions { get; }

    /// <summary>
    /// Gets the settings items displayed in this plugin's detail dialog.
    /// </summary>
    public virtual IReadOnlyList<SettingsItem>? SettingsItems => null;

    /// <summary>
    /// Gets the permission-related settings items aggregated into the Permissions &amp; Approval page.
    /// </summary>
    public virtual IReadOnlyList<SettingsItem>? PermissionSettingsItems => null;

    /// <summary>
    /// Gets whether this plugin provides an inline quick-settings control on its overview card.
    /// </summary>
    public virtual bool HasQuickSettings => false;

    private readonly SourceCache<ChatPluginWarning, string> _warningsSource = new(x => x.Key);
    private readonly IDisposable _warningsConnection;

    protected ChatPlugin(string name)
    {
        Name = name;
        Warnings = _warningsSource.Connect()
            .ObserveOnAvaloniaDispatcher()
            .BindEx(out _warningsConnection);
    }

    /// <summary>
    /// Creates a fresh inline quick-settings control for this plugin's overview card, or null if none is provided.
    /// Implementations must return a new <see cref="Control"/> instance on every call.
    /// </summary>
    public virtual Control? CreateQuickSettingsControl() => null;

    /// <summary>
    /// Gets the list of functions provided by this plugin.
    /// </summary>
    public abstract IReadOnlyList<ChatFunction> GetChatFunctions();

    /// <summary>
    /// Resolves the runtime functions exposed by this plugin for the target assistant configuration.
    /// </summary>
    public virtual ValueTask<IReadOnlyList<ChatFunction>> GetAvailableFunctionsAsync(
        AssistantConfiguration configuration,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult(GetChatFunctions());

    /// <summary>
    /// Creates an immutable, host-owned generation snapshot for the specified enabled functions.
    /// </summary>
    public abstract ChatPluginSnapshot CreateSnapshot(
        NumberedDeduplicator pluginNameDeduplicator,
        NumberedDeduplicator functionNameDeduplicator,
        IReadOnlyList<ChatFunction> actualFunctions
    );

    public virtual void Dispose()
    {
        _warningsConnection.Dispose();
        _warningsSource.Dispose();
        GC.SuppressFinalize(this);
    }

    public void SetWarning(string key, IDynamicLocaleKey? messageKey, ICommand? command = null)
    {
        if (messageKey is not null)
        {
            _warningsSource.AddOrUpdate(new ChatPluginWarning(key, messageKey, command));
        }
        else
        {
            RemoveWarning(key);
        }
    }

    public void RemoveWarning(string key) => _warningsSource.RemoveKey(key);
}

public sealed record ChatPluginWarning(string Key, IDynamicLocaleKey MessageKey, ICommand? Command = null)
{
    public IDynamicLocaleKey? ActionButtonContentKey =>
        Command is null ? null : new DynamicLocaleKey(LocaleKey.ChatPluginPage_WarningActionButton_Content);
}

public abstract class ChatPlugin<TChatFunction> : ChatPlugin where TChatFunction : ChatFunction
{
    public override IReadOnlyBindableList<ChatFunction> Functions { get; }

    protected readonly SourceList<TChatFunction> _functionsSource = new();
    private readonly IDisposable _functionsConnection;

    protected ChatPlugin(string name) : base(name)
    {
        Functions = _functionsSource
            .Connect()
            .Cast(ChatFunction (x) => x)
            .ObserveOnAvaloniaDispatcher()
            .BindEx(out _functionsConnection);
    }

    public override IReadOnlyList<ChatFunction> GetChatFunctions() => _functionsSource.Items;

    public override void Dispose()
    {
        base.Dispose();

        _functionsSource.Dispose();
        _functionsConnection.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Utility hook to bypass permission consent.
    /// Used when a function needs to handle its own permission consent logic, or when the plugin is trusted and does not require user consent.
    /// </summary>
    /// <param name="context">The current tool invocation.</param>
    /// <param name="request">The proposed consent request.</param>
    /// <returns>Approval for this invocation.</returns>
    protected static bool? BypassPermissionConsentHook(FunctionCallContext context, PermissionConsentRequest request) => true;
}

/// <summary>
/// Common implementation for in-process managed chat tools.
/// </summary>
public abstract class NativeChatPlugin(string name) : ChatPlugin<NativeChatFunction>(name)
{
    /// <inheritdoc />
    public abstract override NativeChatPluginSnapshot CreateSnapshot(
        NumberedDeduplicator pluginNameDeduplicator,
        NumberedDeduplicator functionNameDeduplicator,
        IReadOnlyList<ChatFunction> actualFunctions
    );
}

/// <summary>
/// Chat plugin implemented natively in Everywhere.
/// </summary>
public abstract class BuiltInChatPlugin(string name) : NativeChatPlugin(name)
{
    public override sealed string Key => $"builtin.{Name}";

    /// <inheritdoc />
    public sealed override BuiltInChatPluginSnapshot CreateSnapshot(
        NumberedDeduplicator pluginNameDeduplicator,
        NumberedDeduplicator functionNameDeduplicator,
        IReadOnlyList<ChatFunction> actualFunctions
    ) => new(this, pluginNameDeduplicator, functionNameDeduplicator, actualFunctions);
}

/// <summary>
/// A mod-supplied tool group. Register it with <see cref="IChatPluginManager"/> for revocable chat snapshots.
/// Names must be unique among registered mod-supplied tool groups and remain stable across activations.
/// </summary>
public abstract class ModChatPlugin(string name) : NativeChatPlugin(name)
{
    /// <inheritdoc />
    public sealed override string Key => $"mod.{Name}";

    /// <inheritdoc />
    public sealed override ModChatPluginSnapshot CreateSnapshot(
        NumberedDeduplicator pluginNameDeduplicator,
        NumberedDeduplicator functionNameDeduplicator,
        IReadOnlyList<ChatFunction> actualFunctions
    ) => new(this, pluginNameDeduplicator, functionNameDeduplicator, actualFunctions);
}

/// <summary>
/// Chat plugin implemented via Model Context Protocol (MCP).
/// </summary>
public sealed partial class McpChatPlugin : ChatPlugin<McpChatFunction>, ILogger
{
    /// <summary>
    /// Represents a log entry for the MCP plugin.
    /// </summary>
    public sealed record LogEntry(DateTime Timestamp, LogLevel Level, string Message)
    {
        public override string ToString() => $"[{Level}] ({Timestamp:yyyy-MM-dd HH:mm:ss}) {Message}";
    }

    /// <summary>
    /// Gets or sets the unique identifier of this MCP plugin.
    /// </summary>
    public Guid Id { get; set; }

    public override string Key => $"mcp.{Id}";

    public override DynamicLocaleKey HeaderKey => new DirectLocaleKey(TransportConfiguration?.Name ?? string.Empty);

    public override DynamicLocaleKey DescriptionKey => new DirectLocaleKey(TransportConfiguration?.Description ?? string.Empty);

    public override TablerIconKind? Icon => TablerIconKind.Mcp;

    public override ChatPluginBeautifulIcon? BeautifulIcon => _beautifulIcon;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderKey))]
    [NotifyPropertyChangedFor(nameof(DescriptionKey))]
    [NotifyPropertyChangedFor(nameof(Icon))]
    public partial McpTransportConfiguration? TransportConfiguration { get; set; }

    /// <summary>
    /// Gets or sets the default permissions applied to functions of this MCP plugin.
    /// </summary>
    [ObservableProperty]
    public partial ChatFunctionPermissions DefaultPermissions { get; set; } = ChatFunctionPermissions.All;

    [ObservableProperty]
    public partial bool IsRunning { get; set; }

    /// <summary>
    /// Gets the log entries of this plugin.
    /// </summary>
    [DeepObserverIgnore]
    public IReadOnlyBindableList<LogEntry> LogEntries { get; }

    private const int MaxLogEntries = 1000;
    private const int PurgeThreshold = 200;

    private readonly SourceList<LogEntry> _logEntriesSource = new();
    private readonly IDisposable _logEntriesConnection;

    private ChatPluginBeautifulIcon? _beautifulIcon;

    public McpChatPlugin(McpTransportConfiguration mcpTransportConfiguration) : this(Guid.CreateVersion7(), mcpTransportConfiguration) { }

    public McpChatPlugin(Guid id, McpTransportConfiguration mcpTransportConfiguration) : base(id.ToString("N"))
    {
        Id = id;
        TransportConfiguration = mcpTransportConfiguration;

        LogEntries = _logEntriesSource
            .Connect()
            .Buffer(TimeSpan.FromMilliseconds(250))
            .FlattenBufferResult()
            .ObserveOnAvaloniaDispatcher()
            .BindEx(out _logEntriesConnection);
    }

    public void EditFunctions(Action<IExtendedList<McpChatFunction>> updateAction)
    {
        _functionsSource.Edit(updateAction);
    }

    public void UpdateBeautifulIcon(ChatPluginBeautifulIcon? beautifulIcon)
    {
        if (Equals(_beautifulIcon, beautifulIcon)) return;
        _beautifulIcon = beautifulIcon;
        OnPropertyChanged(nameof(BeautifulIcon));
    }

    void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var message = formatter(state, exception);
        _logEntriesSource.Edit(list =>
        {
            list.Add(new LogEntry(DateTime.Now, logLevel, message));
            if (list.Count > MaxLogEntries + PurgeThreshold)
            {
                list.RemoveRange(0, list.Count - MaxLogEntries);
            }
        });
    }

    bool ILogger.IsEnabled(LogLevel logLevel) => true;

    IDisposable? ILogger.BeginScope<TState>(TState state) => null;

    /// <inheritdoc />
    public override McpChatPluginSnapshot CreateSnapshot(
        NumberedDeduplicator pluginNameDeduplicator,
        NumberedDeduplicator functionNameDeduplicator,
        IReadOnlyList<ChatFunction> actualFunctions
    ) => new(this, pluginNameDeduplicator, functionNameDeduplicator, actualFunctions);

    public override void Dispose()
    {
        base.Dispose();

        _logEntriesConnection.Dispose();
        _logEntriesSource.Dispose();
    }
}
