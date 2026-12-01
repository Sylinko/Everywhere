using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;
using Everywhere.Common;
using Everywhere.Extensions;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.Modding;
using Everywhere.Modding.DevHost;
using Everywhere.Modding.Toolchain;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Tabler.Avalonia;

namespace Everywhere.Mods.Creator;

/// <summary>
/// Exposes the three high-leverage mod development tools (<c>prepare_mod_dev_env</c>,
/// <c>manage_mod_dev_host</c>, and <c>manage_mod</c>) under the <c>mod.creator</c> identity.
/// </summary>
public sealed class CreatorChatPlugin : ModChatPlugin
{
    private static readonly ChatPluginBeautifulIcon? CachedBeautifulIcon = LoadBeautifulIcon();

    private readonly DotNetSdkToolchain _toolchain;
    private readonly IModDevHostService _devHostService;
    private readonly IModManager _modManager;
    private readonly ILogger _logger;

    /// <summary>
    /// Action performed by <c>manage_mod_dev_host</c>.
    /// </summary>
    public enum DevHostAction
    {
        /// <summary>Launches a new isolated dev host session.</summary>
        Launch,

        /// <summary>Gracefully stops an active dev host session.</summary>
        Stop,

        /// <summary>Inspects readiness, active mods, and session paths without mutating state.</summary>
        Status
    }

    /// <summary>
    /// Target Everywhere host instance for <c>manage_mod</c>.
    /// </summary>
    public enum ModTarget
    {
        /// <summary>Targets an active isolated Mod Dev Host session.</summary>
        DevHost,

        /// <summary>Targets the running primary Everywhere instance.</summary>
        Main
    }

    /// <summary>
    /// Lifecycle action performed by <c>manage_mod</c>.
    /// </summary>
    public enum ModAction
    {
        /// <summary>Lists installed mods, states, and restart diagnostics without mutating state.</summary>
        List,

        /// <summary>Imports or hot-reloads a local mod archive or unpacked development directory.</summary>
        ImportOrReload,

        /// <summary>Enables an installed mod.</summary>
        Enable,

        /// <summary>Disables an installed mod.</summary>
        Disable,

        /// <summary>Uninstalls an installed mod.</summary>
        Uninstall
    }

    /// <inheritdoc />
    public override IDynamicLocaleKey HeaderKey { get; } = new DynamicLocaleKey(LocaleKey.Creator_Header);

    /// <inheritdoc />
    public override IDynamicLocaleKey DescriptionKey { get; } = new DynamicLocaleKey(LocaleKey.Creator_Description);

    /// <inheritdoc />
    public override TablerIconKind? Icon => TablerIconKind.Sparkles;

    /// <inheritdoc />
    public override ChatPluginBeautifulIcon? BeautifulIcon => CachedBeautifulIcon;

    /// <summary>
    /// Initializes a new <see cref="CreatorChatPlugin"/> bound to host modding services.
    /// </summary>
    public CreatorChatPlugin(
        DotNetSdkToolchain toolchain,
        IModDevHostService devHostService,
        IModManager modManager,
        ILogger logger
    ) : base("creator")
    {
        _toolchain = toolchain;
        _devHostService = devHostService;
        _modManager = modManager;
        _logger = logger;

        var serializerOptions = CreatorJsonSerializerContext.Default.Options;
        _functionsSource.Edit(list =>
        {
            list.Add(
                new NativeChatFunction(
                    PrepareModDevEnvAsync,
                    ChatFunctionPermissions.ProcessAccess,
                    icon: TablerIconKind.Tool,
                    isDefaultBypassApproval: true,
                    canBypassApproval: true,
                    jsonSerializerOptions: serializerOptions));
            list.Add(
                new NativeChatFunction(
                    ManageModDevHostAsync,
                    ChatFunctionPermissions.FullAccess,
                    icon: TablerIconKind.AppWindow,
                    isDefaultBypassApproval: false,
                    canBypassApproval: false,
                    beforeCallHook: BuildManageDevHostPreview,
                    permissionConsentHook: InspectDevHostConsent,
                    jsonSerializerOptions: serializerOptions));
            list.Add(
                new NativeChatFunction(
                    ManageModAsync,
                    ChatFunctionPermissions.FullAccess,
                    icon: TablerIconKind.Puzzle,
                    isDefaultBypassApproval: false,
                    canBypassApproval: false,
                    beforeCallHook: BuildManageModPreview,
                    permissionConsentHook: InspectManageModConsent,
                    jsonSerializerOptions: serializerOptions));
        });
    }

    [ChatFunction("prepare_mod_dev_env")]
    [Description(
        "Probes local .NET SDK installations or provisions an isolated portable .NET SDK when requested, " +
        "returning executable, host descriptor (mod-host.json), session root, and recommended EverywherePack build command details.")]
    [DynamicLocaleKey(
        LocaleKey.Creator_PrepareDevEnv_Header,
        LocaleKey.Creator_PrepareDevEnv_Description)]
    private async Task<string> PrepareModDevEnvAsync(
        [FromChatServices] IChatPluginDisplaySink displaySink,
        [Description("Download and provision a managed portable .NET SDK if no compatible local SDK is found. Default is true.")]
        bool shouldEnsureSdk = true,
        CancellationToken cancellationToken = default
    )
    {
        await displaySink.AppendDynamicLocaleKeyAsync(new DynamicLocaleKey(LocaleKey.Creator_ProbingSdk));

        try
        {
            DotNetSdkInstallation? sdk;
            if (shouldEnsureSdk)
            {
                var reportedProvisioning = 0;
                var progress = new Progress<DotNetSdkInstallProgress>(update =>
                {
                    if (update.Stage is DotNetSdkInstallStage.DownloadingArchive or DotNetSdkInstallStage.ExtractingArchive &&
                        Interlocked.Exchange(ref reportedProvisioning, 1) == 0)
                    {
                        displaySink.AppendDynamicLocaleKeyAsync(new DynamicLocaleKey(LocaleKey.Creator_ProvisioningSdk)).Detach();
                    }
                });

                sdk = await _toolchain.EnsureSdkAsync(progress: progress, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else
            {
                sdk = await _toolchain.TryFindLocalSdkAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            var hostDirectory = Path.GetFullPath(AppContext.BaseDirectory);
            var hostDescriptorPath = Path.Combine(hostDirectory, "mod-host.json");
            var dotnetCommand = sdk is not null ? $"\"{sdk.DotNetExecutablePath}\"" : "dotnet";
            var packHint =
                $"{dotnetCommand} build <ProjectPath> -c Release -t:EverywherePack -nodeReuse:false -p:EverywhereHost=\"{hostDirectory}\"";

            var result = new PrepareModDevEnvResult(
                sdk is null ? null : new SdkInfoResult(
                    sdk.DotNetExecutablePath,
                    sdk.DotNetRoot,
                    sdk.SdkVersion,
                    sdk.Source.ToString()),
                hostDirectory,
                hostDescriptorPath,
                Environment.ProcessPath,
                RuntimeConstants.UserFolderPath,
                RuntimeConstants.GetUserFolderPath("sessions", "mod-dev-host"),
                packHint);

            return SerializeResult(result, CreatorJsonSerializerContext.Default.PrepareModDevEnvResult);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not HandledException)
        {
            _logger.LogWarning(ex, "Failed to prepare mod development environment.");
            throw new HandledException(
                ex,
                LocaleKey.Creator_OperationFailed_ErrorMessage,
                showDetails: true);
        }
    }

    [ChatFunction("manage_mod_dev_host")]
    [Description(
        "Launches, stops, or inspects Watchdog-supervised isolated Mod Dev Host sessions (--dev-host). " +
        "Returns non-exclusive shared devhost.log and process.log paths readable directly via read_file or terminal tools.")]
    [DynamicLocaleKey(
        LocaleKey.Creator_ManageDevHost_Header,
        LocaleKey.Creator_ManageDevHost_Description)]
    private async Task<string> ManageModDevHostAsync(
        [FromChatServices] IChatPluginDisplaySink displaySink,
        [Description("DevHost lifecycle action: Launch, Stop, or Status.")]
        DevHostAction action,
        [Description("Optional target session ID. Named Launch sessions persist under ~/.everywhere/sessions/mod-dev-host/<sessionId>.")]
        string? sessionId = null,
        [Description("Use headless Skia rendering instead of a visible desktop window on Launch. Default is true.")]
        bool isHeadless = true,
        [Description("Optional local mod .zip archives or unpacked dev directories to import at Launch startup.")]
        string[]? devModPaths = null,
        [Description("Skip built-in mods so only supplied dev mods load on Launch. Default is false.")]
        bool onlyDevMods = false,
        [Description("Startup readiness timeout in seconds (5-180) on Launch. Default is 45.")]
        int startupTimeoutSeconds = 45,
        CancellationToken cancellationToken = default
    )
    {
        switch (action)
        {
            case DevHostAction.Launch:
            {
                await displaySink.AppendDynamicLocaleKeyAsync(new DynamicLocaleKey(LocaleKey.Creator_LaunchingDevHost));
                var clampedTimeout = Math.Clamp(startupTimeoutSeconds, 5, 180);
                var normalizedPaths = devModPaths?
                    .Where(static p => !string.IsNullOrWhiteSpace(p))
                    .Select(static p => p.Trim())
                    .ToArray() ?? [];

                try
                {
                    var session = await _devHostService.LaunchAsync(
                        new ModDevHostLaunchOptions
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
                            LocaleKey.Creator_DevHostLaunched,
                            new DirectLocaleKey(session.SessionId)));

                    return SerializeResult(
                        new DevHostLaunchResult(
                            session.SessionId,
                            session.ProcessId,
                            session.IsHeadless,
                            session.ProfileDirectory,
                            session.LogFilePath,
                            session.ProcessLogPath,
                            status),
                        CreatorJsonSerializerContext.Default.DevHostLaunchResult);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not HandledException)
                {
                    _logger.LogWarning(ex, "Failed to launch isolated mod dev host.");
                    throw new HandledException(
                        ex,
                        LocaleKey.Creator_OperationFailed_ErrorMessage,
                        showDetails: true);
                }
            }
            case DevHostAction.Stop:
            {
                var session = GetRequiredSession(sessionId);
                try
                {
                    await _devHostService.StopSessionAsync(session.SessionId, cancellationToken).ConfigureAwait(false);
                    await displaySink.AppendDynamicLocaleKeyAsync(
                        new FormattedDynamicLocaleKey(
                            LocaleKey.Creator_DevHostStopped,
                            new DirectLocaleKey(session.SessionId)));

                    return SerializeResult(
                        new DevHostStopResult(session.SessionId, Stopped: true, session.ExitCode),
                        CreatorJsonSerializerContext.Default.DevHostStopResult);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not HandledException)
                {
                    _logger.LogWarning(ex, "Failed to stop mod dev host session {SessionId}.", session.SessionId);
                    throw new HandledException(
                        ex,
                        LocaleKey.Creator_OperationFailed_ErrorMessage,
                        showDetails: true);
                }
            }
            case DevHostAction.Status:
            {
                if (!string.IsNullOrWhiteSpace(sessionId))
                {
                    return await InvokeSessionAsync(
                        sessionId,
                        async session =>
                        {
                            var status = await session.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                            var activeSummaries = _devHostService.Sessions.Count > 0 ?
                                _devHostService.Sessions.Select(ToSummary).ToArray() :
                                [ToSummary(session)];
                            return SerializeResult(
                                new DevHostStatusResult(activeSummaries, status),
                                CreatorJsonSerializerContext.Default.DevHostStatusResult);
                        }).ConfigureAwait(false);
                }

                var activeSessions = _devHostService.Sessions;
                if (activeSessions.Count == 0)
                {
                    return SerializeResult(
                        new DevHostStatusResult([], Status: null),
                        CreatorJsonSerializerContext.Default.DevHostStatusResult);
                }

                var summaries = activeSessions.Select(ToSummary).ToArray();
                if (activeSessions.Count == 1)
                {
                    var soleSession = activeSessions.First();
                    return await InvokeSessionAsync(
                        soleSession.SessionId,
                        async session =>
                        {
                            var status = await session.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                            return SerializeResult(
                                new DevHostStatusResult(summaries, status),
                                CreatorJsonSerializerContext.Default.DevHostStatusResult);
                        }).ConfigureAwait(false);
                }

                return SerializeResult(
                    new DevHostStatusResult(summaries, Status: null),
                    CreatorJsonSerializerContext.Default.DevHostStatusResult);
            }
            default:
            {
                throw new HandledFunctionInvokingException(
                    HandledFunctionInvokingExceptionType.ArgumentError,
                    nameof(action),
                    new ArgumentOutOfRangeException(nameof(action), action, "Invalid dev host action."));
            }
        }
    }

    [ChatFunction("manage_mod")]
    [Description(
        "Lists, imports/hot-reloads, enables, disables, or uninstalls mods inside either an isolated Mod Dev Host session " +
        "or the main Everywhere host instance.")]
    [DynamicLocaleKey(
        LocaleKey.Creator_ManageMod_Header,
        LocaleKey.Creator_ManageMod_Description)]
    private async Task<string> ManageModAsync(
        [FromChatServices] IChatPluginDisplaySink displaySink,
        [Description("Lifecycle action: List, ImportOrReload, Enable, Disable, or Uninstall.")]
        ModAction action,
        [Description("Target host: DevHost (default) or Main.")]
        ModTarget target = ModTarget.DevHost,
        [Description("Optional DevHost session ID. Defaults to the sole active session when only one is running.")]
        string? sessionId = null,
        [Description("Path to local mod .zip or unpacked development directory (required for ImportOrReload).")]
        string? path = null,
        [Description("Target mod ID (required for Enable, Disable, and Uninstall).")]
        string? modId = null,
        [Description("Cascade enable/disable/uninstall to dependents or dependencies. Default is false.")]
        bool shouldCascade = false,
        CancellationToken cancellationToken = default
    )
    {
        if (target == ModTarget.Main)
        {
            return await ManageMainModAsync(displaySink, action, path, modId, shouldCascade, cancellationToken).ConfigureAwait(false);
        }

        if (target != ModTarget.DevHost)
        {
            throw new HandledFunctionInvokingException(
                HandledFunctionInvokingExceptionType.ArgumentError,
                nameof(target),
                new ArgumentOutOfRangeException(nameof(target), target, "Invalid mod target."));
        }

        return await InvokeSessionAsync(
            sessionId,
            async session =>
            {
                if (action == ModAction.List)
                {
                    var status = await session.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                    var items = status.Mods
                        .Select(static m => new ManageModItemResult(
                            m.Id,
                            m.Version,
                            m.SourceId,
                            m.IsEnabled,
                            m.State.ToString(),
                            m.SkipReason?.ToString(),
                            m.Diagnostics))
                        .ToArray();

                    return SerializeResult(
                        new ManageModListResult(
                            nameof(ModTarget.DevHost),
                            session.SessionId,
                            status.IsRestartRequired,
                            status.LaunchMode.ToString(),
                            SafeModeReason: null,
                            items,
                            status.Diagnostics),
                        CreatorJsonSerializerContext.Default.ManageModListResult);
                }

                ModDevHostOperationOutcome outcome;
                switch (action)
                {
                    case ModAction.ImportOrReload:
                    {
                        var normalizedPath = RequireArgument(path, nameof(path), "path is required for ImportOrReload.");
                        outcome = await session.ImportOrReloadModAsync(normalizedPath, cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    case ModAction.Enable:
                    {
                        var normalizedModId = RequireArgument(modId, nameof(modId), "modId is required for Enable.");
                        outcome = await session.SetModEnabledAsync(normalizedModId, true, shouldCascade, cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    case ModAction.Disable:
                    {
                        var normalizedModId = RequireArgument(modId, nameof(modId), "modId is required for Disable.");
                        outcome = await session.SetModEnabledAsync(normalizedModId, false, shouldCascade, cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    case ModAction.Uninstall:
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
                            new ArgumentOutOfRangeException(nameof(action), action, "Invalid mod action."));
                    }
                }

                await displaySink.AppendDynamicLocaleKeyAsync(
                    new FormattedDynamicLocaleKey(
                        LocaleKey.Creator_ModActionCompleted,
                        new DirectLocaleKey($"DevHost:{session.SessionId}"),
                        new DirectLocaleKey(action.ToString()),
                        new DirectLocaleKey(outcome.Status.ToString())));

                return SerializeResult(
                    new ManageModOperationResult(
                        nameof(ModTarget.DevHost),
                        session.SessionId,
                        outcome.IsSuccess,
                        outcome.Status.ToString(),
                        outcome.Message,
                        outcome.Diagnostics),
                    CreatorJsonSerializerContext.Default.ManageModOperationResult);
            }).ConfigureAwait(false);
    }

    private async Task<string> ManageMainModAsync(
        IChatPluginDisplaySink displaySink,
        ModAction action,
        string? path,
        string? modId,
        bool shouldCascade,
        CancellationToken cancellationToken
    )
    {
        if (action == ModAction.List)
        {
            var items = _modManager.InstalledMods
                .Select(static m => new ManageModItemResult(
                    m.Id,
                    m.Version,
                    m.SourceId,
                    m.IsEnabled,
                    m.State.ToString(),
                    m.SkipReason?.ToString(),
                    m.Diagnostics.Select(static d => $"{d.ModId}: {d.Code}: {d.Detail}").ToArray()))
                .ToArray();

            return SerializeResult(
                new ManageModListResult(
                    nameof(ModTarget.Main),
                    SessionId: null,
                    _modManager.IsRestartRequired,
                    _modManager.LaunchMode.ToString(),
                    _modManager.SafeModeReason.ToString(),
                    items,
                    _modManager.RestartDiagnostics.Select(static d => $"{d.ModId}: {d.Code}: {d.Detail}").ToArray()),
                CreatorJsonSerializerContext.Default.ManageModListResult);
        }

        ModOperationResult result;
        switch (action)
        {
            case ModAction.ImportOrReload:
            {
                var rawPath = RequireArgument(path, nameof(path), "path is required for ImportOrReload.");
                var fullPath = Path.GetFullPath(rawPath.Trim().Trim('"'));
                result = Directory.Exists(fullPath) ?
                    await _modManager.ImportDirectoryAsync(fullPath, cancellationToken).ConfigureAwait(false) :
                    await _modManager.ImportZipAsync(fullPath, cancellationToken).ConfigureAwait(false);
                break;
            }
            case ModAction.Enable:
            {
                var normalizedModId = RequireArgument(modId, nameof(modId), "modId is required for Enable.");
                result = await _modManager.SetEnabledAsync(
                        normalizedModId,
                        isEnabled: true,
                        shouldCascadeDependents: shouldCascade,
                        shouldCascadeDependencies: shouldCascade,
                        cancellationToken)
                    .ConfigureAwait(false);
                break;
            }
            case ModAction.Disable:
            {
                var normalizedModId = RequireArgument(modId, nameof(modId), "modId is required for Disable.");
                result = await _modManager.SetEnabledAsync(
                        normalizedModId,
                        isEnabled: false,
                        shouldCascadeDependents: shouldCascade,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                break;
            }
            case ModAction.Uninstall:
            {
                var normalizedModId = RequireArgument(modId, nameof(modId), "modId is required for Uninstall.");
                result = await _modManager.UninstallAsync(
                        normalizedModId,
                        shouldDeleteData: false,
                        shouldCascadeDependents: shouldCascade,
                        shouldRemoveOrphanDependencies: true,
                        cancellationToken)
                    .ConfigureAwait(false);
                break;
            }
            default:
            {
                throw new HandledFunctionInvokingException(
                    HandledFunctionInvokingExceptionType.ArgumentError,
                    nameof(action),
                    new ArgumentOutOfRangeException(nameof(action), action, "Invalid mod action."));
            }
        }

        var isSuccess = result.Status is ModOperationStatus.Applied or ModOperationStatus.RestartRequired;
        await displaySink.AppendDynamicLocaleKeyAsync(
            new FormattedDynamicLocaleKey(
                LocaleKey.Creator_ModActionCompleted,
                new DirectLocaleKey(nameof(ModTarget.Main)),
                new DirectLocaleKey(action.ToString()),
                new DirectLocaleKey(result.Status.ToString())));

        return SerializeResult(
            new ManageModOperationResult(
                nameof(ModTarget.Main),
                SessionId: null,
                isSuccess,
                result.Status.ToString(),
                result.Message,
                result.Diagnostics.Select(static d => $"{d.ModId}: {d.Code}: {d.Detail}").ToArray()),
            CreatorJsonSerializerContext.Default.ManageModOperationResult);
    }

    private IModDevHostSession GetRequiredSession(string? sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            var normalizedId = sessionId.Trim();
            if (_devHostService.TryGetSession(normalizedId) is { } session)
            {
                return session;
            }

            throw new HandledException(
                new KeyNotFoundException($"Isolated mod dev host session '{normalizedId}' was not found."),
                LocaleKey.Creator_SessionNotFound_ErrorMessage,
                showDetails: true);
        }

        var activeSessions = _devHostService.Sessions;
        if (activeSessions.Count == 1)
        {
            return activeSessions.First();
        }

        var message = activeSessions.Count == 0
            ? "No active mod dev host session is running. Launch a session first or provide sessionId."
            : $"Multiple mod dev host sessions are active ({string.Join(", ", activeSessions.Select(static s => s.SessionId))}). Specify sessionId.";

        throw new HandledFunctionInvokingException(
            activeSessions.Count == 0
                ? HandledFunctionInvokingExceptionType.ArgumentMissing
                : HandledFunctionInvokingExceptionType.ArgumentError,
            nameof(sessionId),
            new ArgumentException(message, nameof(sessionId)));
    }

    private async Task<TResult> InvokeSessionAsync<TResult>(string? sessionId, Func<IModDevHostSession, Task<TResult>> action)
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

            _logger.LogWarning(ex, "Mod dev host RPC failed for session {SessionId}.", session.SessionId);
            throw new HandledException(
                detailedException,
                LocaleKey.Creator_OperationFailed_ErrorMessage,
                showDetails: true);
        }
    }

    private static bool? InspectDevHostConsent(FunctionCallContext context, PermissionConsentRequest request) =>
        TryGetEnumArgument(context.FunctionCallContent.Arguments, "action", out DevHostAction action) &&
        action == DevHostAction.Status ?
            true :
            null;

    private static bool? InspectManageModConsent(FunctionCallContext context, PermissionConsentRequest request) =>
        TryGetEnumArgument(context.FunctionCallContent.Arguments, "action", out ModAction action) &&
        action == ModAction.List ?
            true :
            null;

    private static ChatPluginDisplayBlock? BuildManageDevHostPreview(FunctionCallContent content)
    {
        if (!TryGetEnumArgument(content.Arguments, "action", out DevHostAction action))
        {
            return null;
        }

        var sessionText = content.Arguments?.TryGetString("sessionId", out var sessionId) == true &&
            !string.IsNullOrWhiteSpace(sessionId) ?
                sessionId.Trim() :
                "<auto>";

        if (action == DevHostAction.Launch)
        {
            var isHeadless = !TryGetBoolArgument(content.Arguments, "isHeadless", out var parsedHeadless) || parsedHeadless;
            var mode = isHeadless ? "headless" : "windowed";
            return new ChatPluginTextDisplayBlock($"[DevHost] Launch ({mode}, session: {sessionText})");
        }

        return new ChatPluginTextDisplayBlock($"[DevHost] {action} (session: {sessionText})");
    }

    private static ChatPluginDisplayBlock? BuildManageModPreview(FunctionCallContent content)
    {
        if (!TryGetEnumArgument(content.Arguments, "action", out ModAction action))
        {
            return null;
        }

        var target = TryGetEnumArgument(content.Arguments, "target", out ModTarget parsedTarget) ?
            parsedTarget :
            ModTarget.DevHost;

        var targetBadge = target == ModTarget.Main ?
            "[Main]" :
            content.Arguments?.TryGetString("sessionId", out var sessionId) == true && !string.IsNullOrWhiteSpace(sessionId) ?
                $"[DevHost: {sessionId.Trim()}]" :
                "[DevHost]";

        var subject = content.Arguments?.TryGetString("modId", out var modId) == true && !string.IsNullOrWhiteSpace(modId) ?
            modId.Trim() :
            content.Arguments?.TryGetString("path", out var path) == true && !string.IsNullOrWhiteSpace(path) ?
                path.Trim() :
                null;

        var cascadeSuffix = TryGetBoolArgument(content.Arguments, "shouldCascade", out var shouldCascade) && shouldCascade ?
            " [cascade]" :
            string.Empty;

        var summary = subject is null ?
            $"{targetBadge} {action}{cascadeSuffix}" :
            $"{targetBadge} {action}: {subject}{cascadeSuffix}";
        return new ChatPluginTextDisplayBlock(summary);
    }

    private static bool TryGetEnumArgument<TEnum>(IDictionary<string, object?>? arguments, string key, out TEnum value)
        where TEnum : struct, Enum
    {
        value = default;
        if (arguments is null || !arguments.TryGetValue(key, out var raw))
        {
            return false;
        }

        if (raw is TEnum typed)
        {
            value = typed;
            return true;
        }

        return arguments.TryGetString(key, out var text) && Enum.TryParse(text.Trim(), ignoreCase: true, out value);
    }

    private static bool TryGetBoolArgument(IDictionary<string, object?>? arguments, string key, out bool value)
    {
        value = false;
        if (arguments is null || !arguments.TryGetValue(key, out var raw))
        {
            return false;
        }

        switch (raw)
        {
            case bool b:
            {
                value = b;
                return true;
            }
            case JsonElement { ValueKind: JsonValueKind.True }:
            {
                value = true;
                return true;
            }
            case JsonElement { ValueKind: JsonValueKind.False }:
            {
                value = false;
                return true;
            }
            default:
            {
                return false;
            }
        }
    }

    private static DevHostSessionSummaryResult ToSummary(IModDevHostSession session) => new(
        session.SessionId,
        session.ProcessId,
        session.IsHeadless,
        session.ProfileDirectory,
        session.LogFilePath,
        session.ProcessLogPath,
        session.HasExited,
        session.ExitCode);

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

    private static ChatPluginBeautifulIcon? LoadBeautifulIcon()
    {
        using var stream = typeof(CreatorChatPlugin).Assembly.GetManifestResourceStream("Everywhere.Mods.Creator.Assets.Creator.svg");
        if (stream is null) return null;

        using var reader = new StreamReader(stream);
        return new ChatPluginBeautifulIcon.Image(reader.ReadToEnd());
    }

    private static string SerializeResult<T>(T value, JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Serialize(value, typeInfo);

    /// <summary>Result payload returned by <c>prepare_mod_dev_env</c>.</summary>
    public sealed record PrepareModDevEnvResult(
        SdkInfoResult? Sdk,
        string HostDirectory,
        string HostDescriptorPath,
        string? EverywhereExecutablePath,
        string UserFolderPath,
        string ModSessionsDirectory,
        string RecommendedPackCommandHint
    );

    /// <summary>Resolved .NET SDK installation details.</summary>
    public sealed record SdkInfoResult(
        string DotNetExecutablePath,
        string DotNetRoot,
        string SdkVersion,
        string Source
    );

    /// <summary>Result payload returned when launching a Mod Dev Host session.</summary>
    public sealed record DevHostLaunchResult(
        string SessionId,
        int ProcessId,
        bool IsHeadless,
        string ProfileDirectory,
        string LogFilePath,
        string ProcessLogPath,
        ModDevHostStatus Status
    );

    /// <summary>Result payload returned when stopping a Mod Dev Host session.</summary>
    public sealed record DevHostStopResult(
        string SessionId,
        bool Stopped,
        int? ExitCode
    );

    /// <summary>Summary of a tracked Mod Dev Host session.</summary>
    public sealed record DevHostSessionSummaryResult(
        string SessionId,
        int ProcessId,
        bool IsHeadless,
        string ProfileDirectory,
        string LogFilePath,
        string ProcessLogPath,
        bool HasExited,
        int? ExitCode
    );

    /// <summary>Result payload returned by <c>manage_mod_dev_host(Status)</c>.</summary>
    public sealed record DevHostStatusResult(
        IReadOnlyList<DevHostSessionSummaryResult> ActiveSessions,
        ModDevHostStatus? Status
    );

    /// <summary>Mod snapshot item returned by <c>manage_mod(List)</c>.</summary>
    public sealed record ManageModItemResult(
        string Id,
        string Version,
        string SourceId,
        bool IsEnabled,
        string State,
        string? SkipReason,
        IReadOnlyList<string> Diagnostics
    );

    /// <summary>Result payload returned by <c>manage_mod(List)</c>.</summary>
    public sealed record ManageModListResult(
        string Target,
        string? SessionId,
        bool IsRestartRequired,
        string LaunchMode,
        string? SafeModeReason,
        IReadOnlyList<ManageModItemResult> Mods,
        IReadOnlyList<string> Diagnostics
    );

    /// <summary>Result payload returned by mutating <c>manage_mod</c> operations.</summary>
    public sealed record ManageModOperationResult(
        string Target,
        string? SessionId,
        bool IsSuccess,
        string Status,
        string? Message,
        IReadOnlyList<string> Diagnostics
    );
}
