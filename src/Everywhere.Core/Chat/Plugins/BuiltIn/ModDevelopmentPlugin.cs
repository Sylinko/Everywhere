using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Everywhere.Chat.Permissions;
using Everywhere.Common;
using Everywhere.Harness;
using Everywhere.Modding.TestHost;
using Everywhere.Storage;
using Microsoft.Extensions.Logging;
using Tabler.Avalonia;

namespace Everywhere.Chat.Plugins.BuiltIn;

/// <summary>
/// Exposes isolated mod test-host lifecycle, log inspection, and UI automation tools as an opt-in <see cref="BuiltInChatPlugin"/>.
/// </summary>
public sealed class ModDevelopmentPlugin : BuiltInChatPlugin
{
    private static readonly JsonSerializerOptions ResultJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <inheritdoc />
    public override IDynamicLocaleKey HeaderKey { get; } = new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_ModDevelopment_Header);

    /// <inheritdoc />
    public override IDynamicLocaleKey DescriptionKey { get; } = new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_ModDevelopment_Description);

    /// <inheritdoc />
    public override TablerIconKind? Icon => TablerIconKind.Puzzle;

    private readonly IModTestHostService _testHostService;
    private readonly IBlobStorage _blobStorage;
    private readonly ILogger<ModDevelopmentPlugin> _logger;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    private enum ModLifecycleAction
    {
        ImportOrReload,
        Enable,
        Disable,
        Uninstall
    }

    public ModDevelopmentPlugin(
        IModTestHostService testHostService,
        IBlobStorage blobStorage,
        ILogger<ModDevelopmentPlugin> logger
    ) : base("mod_development")
    {
        _testHostService = testHostService;
        _blobStorage = blobStorage;
        _logger = logger;

        _functionsSource.Edit(list =>
        {
            list.Add(
                new NativeChatFunction(
                    LaunchTestHostAsync,
                    ChatFunctionPermissions.FullAccess,
                    icon: TablerIconKind.PlayerPlay,
                    canBypassApproval: false));
            list.Add(
                new NativeChatFunction(
                    StopTestHostAsync,
                    ChatFunctionPermissions.ProcessAccess,
                    icon: TablerIconKind.PlayerStop));
            list.Add(
                new NativeChatFunction(
                    GetTestHostStatusAsync,
                    ChatFunctionPermissions.ScreenRead,
                    icon: TablerIconKind.Heartbeat,
                    supportsParallelInvoke: true));
            list.Add(
                new NativeChatFunction(
                    ManageTestHostModAsync,
                    ChatFunctionPermissions.FullAccess,
                    icon: TablerIconKind.Puzzle,
                    canBypassApproval: false));
            list.Add(
                new NativeChatFunction(
                    ListTestHostWindowsAsync,
                    ChatFunctionPermissions.ScreenRead,
                    icon: TablerIconKind.AppWindow,
                    supportsParallelInvoke: true));
            list.Add(
                new NativeChatFunction(
                    OpenTestHostPageAsync,
                    ChatFunctionPermissions.ScreenRead,
                    icon: TablerIconKind.Route));
            list.Add(
                new NativeChatFunction(
                    InspectTestHostUiAsync,
                    ChatFunctionPermissions.ScreenRead,
                    icon: TablerIconKind.Hierarchy,
                    supportsParallelInvoke: true));
            list.Add(
                new NativeChatFunction(
                    CaptureTestHostScreenshotAsync,
                    ChatFunctionPermissions.ScreenRead,
                    icon: TablerIconKind.Camera));
            list.Add(
                new NativeChatFunction(
                    InteractTestHostUiAsync,
                    ChatFunctionPermissions.ScreenAccess,
                    icon: TablerIconKind.Click,
                    canBypassApproval: false));
        });
    }

    [ChatFunction("launch_mod_test_host")]
    [Description(
        "Launches a side-effect-isolated Everywhere test host instance over ProcessIsolation RPC for verifying mods. " +
        "Optionally pre-loads local mod .zip archives or unpacked dev directories. Headless mode uses offscreen Skia rendering by default. " +
        "Returns non-exclusive shared LogFilePath and ProcessLogPath paths that you can inspect directly via read_file, search_file_content, or terminal commands.")]
    [DynamicLocaleKey(
        LocaleKey.BuiltInChatPlugin_ModDevelopment_LaunchTestHost_Header,
        LocaleKey.BuiltInChatPlugin_ModDevelopment_LaunchTestHost_Description)]
    private async Task<string> LaunchTestHostAsync(
        [FromChatServices] IChatPluginDisplaySink displaySink,
        [Description("Use headless Skia rendering instead of a visible desktop window. Default is true.")]
        bool isHeadless = true,
        [Description("Optional local mod .zip archive paths or unpacked development directories to import and activate at startup.")]
        string[]? devModPaths = null,
        [Description("Skip built-in mods so only supplied dev mods load. Default is false.")]
        bool onlyDevMods = false,
        [Description("Startup readiness timeout in seconds (5-180). Default is 45.")]
        int startupTimeoutSeconds = 45,
        [Description("Optional session ID. Named sessions persist their profile under ~/.everywhere/sessions/mod-host/<sessionId>; omit for an ephemeral auto-cleaned session.")]
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        await displaySink.AppendDynamicLocaleKeyAsync(
            new DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_ModDevelopment_Launching));

        var clampedTimeout = Math.Clamp(startupTimeoutSeconds, 5, 180);
        var normalizedPaths = devModPaths?
            .AsValueEnumerable()
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Select(static p => p.Trim())
            .ToArray() ?? [];

        try
        {
            var session = await _testHostService.LaunchAsync(
                new ModTestHostLaunchOptions
                {
                    IsHeadless = isHeadless,
                    DevModPaths = normalizedPaths,
                    OnlyDevMods = onlyDevMods,
                    StartupTimeout = TimeSpan.FromSeconds(clampedTimeout),
                    SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim()
                },
                cancellationToken).ConfigureAwait(false);

            var status = await session.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            await displaySink.AppendDynamicLocaleKeyAsync(
                new FormattedDynamicLocaleKey(
                    LocaleKey.BuiltInChatPlugin_ModDevelopment_Launched,
                    new DirectLocaleKey(session.SessionId)));

            return SerializeResult(new
            {
                session.SessionId,
                session.ProcessId,
                session.IsHeadless,
                session.ProfileDirectory,
                session.LogFilePath,
                session.ProcessLogPath,
                Status = status
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not HandledException)
        {
            _logger.LogWarning(ex, "Failed to launch isolated mod test host.");
            throw new HandledException(
                ex,
                LocaleKey.BuiltInChatPlugin_ModDevelopment_OperationFailed_ErrorMessage,
                showDetails: true);
        }
    }

    [ChatFunction("stop_mod_test_host")]
    [Description("Gracefully shuts down an isolated mod test host session and removes its temporary profile directory unless launched with a named sessionId.")]
    [DynamicLocaleKey(
        LocaleKey.BuiltInChatPlugin_ModDevelopment_StopTestHost_Header,
        LocaleKey.BuiltInChatPlugin_ModDevelopment_StopTestHost_Description)]
    private async Task<string> StopTestHostAsync(
        [FromChatServices] IChatPluginDisplaySink displaySink,
        [Description("Optional target test host session ID. Defaults to the sole active session when only one is running.")]
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        var session = GetRequiredSession(sessionId);

        try
        {
            await _testHostService.StopSessionAsync(session.SessionId, cancellationToken).ConfigureAwait(false);
            await displaySink.AppendDynamicLocaleKeyAsync(
                new FormattedDynamicLocaleKey(
                    LocaleKey.BuiltInChatPlugin_ModDevelopment_Stopped,
                    new DirectLocaleKey(session.SessionId)));

            return SerializeResult(new
            {
                session.SessionId,
                Stopped = true,
                session.ExitCode
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not HandledException)
        {
            _logger.LogWarning(ex, "Failed to stop mod test host session {SessionId}.", session.SessionId);
            throw new HandledException(
                ex,
                LocaleKey.BuiltInChatPlugin_ModDevelopment_OperationFailed_ErrorMessage,
                showDetails: true);
        }
    }

    [ChatFunction("get_mod_test_host_status")]
    [Description("Gets readiness state, active mod states, skip reasons, and diagnostics from an isolated mod test host session.")]
    [DynamicLocaleKey(
        LocaleKey.BuiltInChatPlugin_ModDevelopment_GetStatus_Header,
        LocaleKey.BuiltInChatPlugin_ModDevelopment_GetStatus_Description)]
    private Task<string> GetTestHostStatusAsync(
        [Description("Optional target test host session ID. Defaults to the sole active session when only one is running.")]
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        return InvokeSessionAsync(
            sessionId,
            async session =>
            {
                var status = await session.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                return SerializeResult(status);
            });
    }

    [ChatFunction("manage_mod_test_host_mod")]
    [Description(
        "Imports/reloads, enables, disables, or uninstalls a mod inside a running isolated test host session.")]
    [DynamicLocaleKey(
        LocaleKey.BuiltInChatPlugin_ModDevelopment_ManageMod_Header,
        LocaleKey.BuiltInChatPlugin_ModDevelopment_ManageMod_Description)]
    private Task<string> ManageTestHostModAsync(
        [FromChatServices] IChatPluginDisplaySink displaySink,
        [Description("Mod lifecycle action: ImportOrReload, Enable, Disable, or Uninstall.")]
        ModLifecycleAction action,
        [Description("Optional target test host session ID. Defaults to the sole active session when only one is running.")]
        string? sessionId = null,
        [Description("Path to local mod .zip or unpacked directory (required for ImportOrReload).")]
        string? path = null,
        [Description("Target mod ID (required for Enable, Disable, and Uninstall).")]
        string? modId = null,
        [Description("Cascade enable/disable/uninstall to dependent mods. Default is false.")]
        bool shouldCascade = false,
        CancellationToken cancellationToken = default)
    {
        return InvokeSessionAsync(
            sessionId,
            async session =>
            {
                ModTestHostOperationOutcome outcome;
                switch (action)
                {
                    case ModLifecycleAction.ImportOrReload:
                    {
                        var normalizedPath = RequireArgument(path, nameof(path), "path is required for ImportOrReload.");
                        outcome = await session.ImportOrReloadModAsync(normalizedPath, cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    case ModLifecycleAction.Enable:
                    {
                        var normalizedModId = RequireArgument(modId, nameof(modId), "modId is required for Enable.");
                        outcome = await session.SetModEnabledAsync(normalizedModId, true, shouldCascade, cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    case ModLifecycleAction.Disable:
                    {
                        var normalizedModId = RequireArgument(modId, nameof(modId), "modId is required for Disable.");
                        outcome = await session.SetModEnabledAsync(normalizedModId, false, shouldCascade, cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    case ModLifecycleAction.Uninstall:
                    {
                        var normalizedModId = RequireArgument(modId, nameof(modId), "modId is required for Uninstall.");
                        outcome = await session.UninstallModAsync(normalizedModId, shouldCascade, cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    default:
                    {
                        throw new HandledFunctionInvokingException(
                            HandledFunctionInvokingExceptionType.ArgumentError,
                            nameof(action),
                            new ArgumentOutOfRangeException(nameof(action), action, "Invalid mod lifecycle action."));
                    }
                }

                await displaySink.AppendDynamicLocaleKeyAsync(
                    new FormattedDynamicLocaleKey(
                        LocaleKey.BuiltInChatPlugin_ModDevelopment_ModActionCompleted,
                        new DirectLocaleKey(action.ToString()),
                        new DirectLocaleKey(outcome.Status.ToString())));

                return SerializeResult(outcome);
            });
    }

    [ChatFunction("list_mod_test_host_windows")]
    [Description("Lists currently open Avalonia windows inside the isolated mod test host.")]
    [DynamicLocaleKey(
        LocaleKey.BuiltInChatPlugin_ModDevelopment_ListWindows_Header,
        LocaleKey.BuiltInChatPlugin_ModDevelopment_ListWindows_Description)]
    private Task<string> ListTestHostWindowsAsync(
        [Description("Optional target test host session ID. Defaults to the sole active session when only one is running.")]
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        return InvokeSessionAsync(
            sessionId,
            async session =>
            {
                var windows = await session.ListWindowsAsync(cancellationToken).ConfigureAwait(false);
                return SerializeResult(windows);
            });
    }

    [ChatFunction("open_mod_test_host_page")]
    [Description(
        "Ensures the isolated test host main window is shown and navigates to a built-in page or mod-registered page by route or title.")]
    [DynamicLocaleKey(
        LocaleKey.BuiltInChatPlugin_ModDevelopment_OpenPage_Header,
        LocaleKey.BuiltInChatPlugin_ModDevelopment_OpenPage_Description)]
    private Task<string> OpenTestHostPageAsync(
        [Description("Route, type name, or navigation title of the page to open.")] string routeOrTitle,
        [Description("Optional target test host session ID. Defaults to the sole active session when only one is running.")]
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedTarget = RequireArgument(routeOrTitle, nameof(routeOrTitle), "routeOrTitle is required.");
        return InvokeSessionAsync(
            sessionId,
            async session =>
            {
                var outcome = await session.OpenPageAsync(normalizedTarget, cancellationToken).ConfigureAwait(false);
                return SerializeResult(outcome);
            });
    }

    [ChatFunction("inspect_mod_test_host_ui")]
    [Description("Captures a bounded Avalonia visual tree snapshot of a window in the isolated mod test host.")]
    [DynamicLocaleKey(
        LocaleKey.BuiltInChatPlugin_ModDevelopment_InspectUi_Header,
        LocaleKey.BuiltInChatPlugin_ModDevelopment_InspectUi_Description)]
    private Task<string> InspectTestHostUiAsync(
        [Description("Optional target test host session ID. Defaults to the sole active session when only one is running.")]
        string? sessionId = null,
        [Description("Optional target window ID from list_mod_test_host_windows. Uses primary window if omitted.")]
        string? windowId = null,
        [Description("Maximum visual tree depth (1-25). Default is 10.")]
        int maxDepth = 10,
        [Description("Maximum total nodes to include (10-1000). Default is 250.")]
        int maxNodes = 250,
        CancellationToken cancellationToken = default)
    {
        var clampedDepth = Math.Clamp(maxDepth, 1, 25);
        var clampedNodes = Math.Clamp(maxNodes, 10, 1000);
        return InvokeSessionAsync(
            sessionId,
            async session =>
            {
                var tree = await session.GetVisualTreeAsync(windowId, clampedDepth, clampedNodes, cancellationToken).ConfigureAwait(false);
                return tree is null ? "No open window found in test host." : SerializeResult(tree);
            });
    }

    [ChatFunction("capture_mod_test_host_screenshot")]
    [Description("Renders a PNG screenshot of an isolated mod test host window via Skia and returns it as an inspectable image attachment.")]
    [DynamicLocaleKey(
        LocaleKey.BuiltInChatPlugin_ModDevelopment_CaptureScreenshot_Header,
        LocaleKey.BuiltInChatPlugin_ModDevelopment_CaptureScreenshot_Description)]
    private Task<VisualAttachmentFunctionResult> CaptureTestHostScreenshotAsync(
        [FromChatServices] IChatPluginDisplaySink displaySink,
        [Description("Optional target test host session ID. Defaults to the sole active session when only one is running.")]
        string? sessionId = null,
        [Description("Optional target window ID from list_mod_test_host_windows. Uses primary window if omitted.")]
        string? windowId = null,
        CancellationToken cancellationToken = default)
    {
        return InvokeSessionAsync(
            sessionId,
            async session =>
            {
                var screenshot = await session.CaptureScreenshotAsync(windowId, cancellationToken).ConfigureAwait(false);
                if (screenshot.PngBytes.Length == 0)
                {
                    throw new InvalidOperationException("The test host returned an empty screenshot.");
                }

                using var stream = new MemoryStream(screenshot.PngBytes, writable: false);
                var blob = await _blobStorage.StorageBlobAsync(stream, "image/png", cancellationToken: cancellationToken).ConfigureAwait(false);

                await displaySink.AppendDynamicLocaleKeyAsync(
                    new FormattedDynamicLocaleKey(
                        LocaleKey.BuiltInChatPlugin_ModDevelopment_ScreenshotCaptured,
                        new DirectLocaleKey($"{screenshot.Width}x{screenshot.Height}"),
                        new DirectLocaleKey(screenshot.WindowId)));

                return new VisualAttachmentFunctionResult(
                    null,
                    new FileAttachment(
                        new DynamicLocaleKey(string.Empty),
                        blob.LocalPath,
                        blob.Sha256,
                        blob.MimeType));
            });
    }

    [ChatFunction("interact_mod_test_host_ui")]
    [Description("Performs a click or text input interaction inside an isolated mod test host window.")]
    [DynamicLocaleKey(
        LocaleKey.BuiltInChatPlugin_ModDevelopment_InteractUi_Header,
        LocaleKey.BuiltInChatPlugin_ModDevelopment_InteractUi_Description)]
    private Task<string> InteractTestHostUiAsync(
        [Description("UI interaction to perform: Click or InputText.")]
        ModTestHostUiAction action,
        [Description("Optional target test host session ID. Defaults to the sole active session when only one is running.")]
        string? sessionId = null,
        [Description("Optional target window ID.")] string? windowId = null,
        [Description("Optional Avalonia control Name to target.")] string? targetName = null,
        [Description("Optional visible text or content substring to match.")] string? targetText = null,
        [Description("Optional window-relative X coordinate when clicking by coordinates.")] double? x = null,
        [Description("Optional window-relative Y coordinate when clicking by coordinates.")] double? y = null,
        [Description("Text to input when action is InputText.")] string? text = null,
        CancellationToken cancellationToken = default)
    {
        return InvokeSessionAsync(
            sessionId,
            async session =>
            {
                var outcome = await session.InteractUiAsync(
                    new ModTestHostInteractionRequest(action, windowId, targetName, targetText, x, y, text),
                    cancellationToken).ConfigureAwait(false);
                return SerializeResult(outcome);
            });
    }

    private IModTestHostSession GetRequiredSession(string? sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            var normalizedId = sessionId.Trim();
            if (_testHostService.TryGetSession(normalizedId) is { } session)
            {
                return session;
            }

            throw new HandledException(
                new KeyNotFoundException($"Isolated mod test host session '{normalizedId}' was not found."),
                LocaleKey.BuiltInChatPlugin_ModDevelopment_SessionNotFound_ErrorMessage,
                showDetails: true);
        }

        var activeSessions = _testHostService.Sessions;
        if (activeSessions.Count == 1)
        {
            return activeSessions.First();
        }

        var message = activeSessions.Count == 0
            ? "No active mod test host session is running. Launch a session first or provide sessionId."
            : $"Multiple mod test host sessions are active ({string.Join(", ", activeSessions.Select(static s => s.SessionId))}). Specify sessionId.";

        throw new HandledFunctionInvokingException(
            activeSessions.Count == 0
                ? HandledFunctionInvokingExceptionType.ArgumentMissing
                : HandledFunctionInvokingExceptionType.ArgumentError,
            nameof(sessionId),
            new ArgumentException(message, nameof(sessionId)));
    }

    private async Task<TResult> InvokeSessionAsync<TResult>(string? sessionId, Func<IModTestHostSession, Task<TResult>> action)
    {
        var session = GetRequiredSession(sessionId);

        try
        {
            return await action(session).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HandledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var outputTail = session.HasExited ? session.GetProcessOutputTail() : string.Empty;
            var detailedException = string.IsNullOrWhiteSpace(outputTail) ?
                ex :
                new InvalidOperationException($"{ex.Message}{Environment.NewLine}Process output:{Environment.NewLine}{outputTail}", ex);

            _logger.LogWarning(ex, "Mod test host RPC failed for session {SessionId}.", session.SessionId);
            throw new HandledException(
                detailedException,
                LocaleKey.BuiltInChatPlugin_ModDevelopment_OperationFailed_ErrorMessage,
                showDetails: true);
        }
    }

    private static string RequireArgument(string? value, string paramName, string message)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value.Trim();
        }

        throw new HandledFunctionInvokingException(
            HandledFunctionInvokingExceptionType.ArgumentMissing,
            paramName,
            new ArgumentException(message, paramName));
    }

    private static string SerializeResult<T>(T value) => JsonSerializer.Serialize(value, ResultJsonOptions);
}
