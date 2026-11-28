using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using Everywhere.CommandLine;
using Everywhere.Common;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.TestHost;
using Everywhere.ProcessIsolation.Rpc;
using Everywhere.ProcessIsolation.Watchdog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Everywhere.ProcessIsolation.ModTestHost;

/// <summary>
/// Launches and controls isolated Everywhere test host instances over <see cref="IModTestHostRpc"/>.
/// </summary>
public sealed class ModTestHostService : IModTestHostService, IAsyncDisposable
{
    private const int MaximumFrameBytes = 32 * 1024 * 1024;
    private const int MaxCapturedOutputLines = 200;

    private readonly IWatchdogManager? _watchdogManager;
    private readonly ILogger<ModTestHostService> _logger;
    private readonly ConcurrentDictionary<string, ModTestHostSession> _sessions = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new <see cref="ModTestHostService"/> instance.
    /// </summary>
    public ModTestHostService(
        IWatchdogManager? watchdogManager = null,
        ILogger<ModTestHostService>? logger = null
    )
    {
        _watchdogManager = watchdogManager;
        _logger = logger ?? NullLogger<ModTestHostService>.Instance;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<IModTestHostSession> Sessions => _sessions.Values.ToArray();

    /// <inheritdoc />
    public async Task<IModTestHostSession> LaunchAsync(
        ModTestHostLaunchOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        var effective = options ?? new ModTestHostLaunchOptions();
        var explicitSessionId = string.IsNullOrWhiteSpace(effective.SessionId) ? null : effective.SessionId.Trim();
        var hasExplicitSessionId = explicitSessionId is not null;
        var sessionId = explicitSessionId ?? $"run-{Guid.NewGuid():N}"[..12];

        if (hasExplicitSessionId && _sessions.ContainsKey(sessionId))
        {
            throw new InvalidOperationException($"An isolated mod test host session with ID '{sessionId}' is already running.");
        }

        var pipeName = $"everywhere.modtesthost.{Environment.ProcessId}.{Guid.NewGuid():N}";
        var explicitProfileDir = string.IsNullOrWhiteSpace(effective.ProfileDirectory) ? null : effective.ProfileDirectory.Trim();
        var ownsProfileDir = !hasExplicitSessionId && explicitProfileDir is null;
        var profileDir = explicitProfileDir is not null ?
            Path.GetFullPath(explicitProfileDir) :
            RuntimeConstants.EnsureSessionFolderPath("mod-host", sessionId);

        var dataDir = Path.Combine(profileDir, "data");
        var userDir = Path.Combine(profileDir, "user");
        var logsDir = Path.Combine(dataDir, "logs");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(userDir);
        Directory.CreateDirectory(logsDir);

        var logFilePath = Entrance.GetIsolatedLogFilePath(dataDir);
        var processLogPath = Path.Combine(logsDir, "process.log");

        var executablePath = ResolveHostExecutablePath(effective.HostExecutablePath);
        var startInfo = new ProcessStartInfo(executablePath)
        {
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment =
            {
                ["EVERYWHERE_DATA_DIR"] = dataDir,
                ["EVERYWHERE_USER_DIR"] = userDir,
                ["EVERYWHERE_CACHE_DIR"] = RuntimeConstants.CacheFolderPath
            }
        };

        if (string.Equals(Path.GetFileNameWithoutExtension(executablePath), "dotnet", StringComparison.OrdinalIgnoreCase) &&
            Assembly.GetEntryAssembly()?.Location is { Length: > 0 } entryAssembly)
        {
            startInfo.ArgumentList.Add(entryAssembly);
        }

        startInfo.ArgumentList.Add(EverywhereCommandLine.IsolatedOption);
        startInfo.ArgumentList.Add(EverywhereCommandLine.ControlPipeOption);
        startInfo.ArgumentList.Add(pipeName);

        if (effective.IsHeadless)
        {
            startInfo.ArgumentList.Add(EverywhereCommandLine.HeadlessOption);
        }

        if (effective.OnlyDevMods)
        {
            startInfo.ArgumentList.Add(EverywhereCommandLine.OnlyDevModsOption);
        }

        foreach (var devMod in effective.DevModPaths)
        {
            if (!string.IsNullOrWhiteSpace(devMod))
            {
                startInfo.ArgumentList.Add(EverywhereCommandLine.DevModOption);
                startInfo.ArgumentList.Add(Path.GetFullPath(devMod));
            }
        }

        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        var session = new ModTestHostSession(
            sessionId,
            pipeName,
            effective.IsHeadless,
            profileDir,
            logFilePath,
            processLogPath,
            ownsProfileDir,
            process,
            RemoveSession);

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"Failed to start isolated test host '{executablePath}'.");
            }

            session.BeginOutputCapture();

            if (_watchdogManager is not null)
            {
                try
                {
                    var lease = await _watchdogManager.RegisterProcessAsync(process).ConfigureAwait(false);
                    session.AttachWatchdogLease(lease);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Watchdog registration skipped for test host session {SessionId}.", sessionId);
                }
            }

            await session.ConnectAndWaitReadyAsync(effective.StartupTimeout, cancellationToken).ConfigureAwait(false);
            _sessions[sessionId] = session;
            _logger.LogInformation(
                "Launched isolated mod test host {SessionId} (PID {ProcessId}, Headless={IsHeadless}).",
                sessionId,
                process.Id,
                effective.IsHeadless);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public IModTestHostSession? TryGetSession(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var session) ? session : null;

    /// <inheritdoc />
    public async Task StopSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryRemove(sessionId, out var session))
        {
            return;
        }

        await session.ShutdownAsync(cancellationToken).ConfigureAwait(false);
        await session.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (var session in _sessions.Values.ToArray())
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }

        _sessions.Clear();
    }

    private void RemoveSession(string sessionId) => _sessions.TryRemove(sessionId, out _);

    private static string ResolveHostExecutablePath(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            return Path.GetFullPath(overridePath.Trim().Trim('"'));
        }

        if (Environment.ProcessPath is { Length: > 0 } currentExe &&
            !string.Equals(Path.GetFileNameWithoutExtension(currentExe), "testhost", StringComparison.OrdinalIgnoreCase))
        {
            return currentExe;
        }

        var candidate = Path.Combine(
            AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "Everywhere.exe" : "Everywhere");
        if (File.Exists(candidate))
        {
            return candidate;
        }

        throw new InvalidOperationException("Could not resolve host executable path for isolated mod test host.");
    }

    private sealed class ModTestHostSession : IModTestHostSession
    {
        private readonly string _pipeName;
        private readonly bool _ownsProfileDir;
        private readonly Process _process;
        private readonly Action<string> _onDisposed;
        private readonly Lock _outputGate = new();
        private readonly Queue<string> _outputLines = new();

        private NamedPipeClientStream? _pipe;
        private RpcConnection? _connection;
        private ModTestHostRpcClient? _client;
        private WatchdogRegistration? _watchdogLease;
        private StreamWriter? _processLogWriter;
        private bool _isDisposed;
        private bool _hasProcessExited;
        private int? _exitCode;

        public ModTestHostSession(
            string sessionId,
            string pipeName,
            bool isHeadless,
            string profileDirectory,
            string logFilePath,
            string processLogPath,
            bool ownsProfileDir,
            Process process,
            Action<string> onDisposed
        )
        {
            SessionId = sessionId;
            _pipeName = pipeName;
            IsHeadless = isHeadless;
            ProfileDirectory = profileDirectory;
            LogFilePath = logFilePath;
            ProcessLogPath = processLogPath;
            _ownsProfileDir = ownsProfileDir;
            _process = process;
            _onDisposed = onDisposed;

            // Open stdout/stderr capture with FileShare.ReadWrite so agents can read or tail live logs concurrently.
            var stream = new FileStream(processLogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            _processLogWriter = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true
            };
        }

        public string SessionId { get; }

        public int ProcessId => HasExited ? -1 : _process.Id;

        public bool IsHeadless { get; }

        public string ProfileDirectory { get; }

        public string LogFilePath { get; }

        public string ProcessLogPath { get; }

        public bool HasExited
        {
            get
            {
                if (_hasProcessExited)
                {
                    return true;
                }

                if (!_process.HasExited)
                {
                    return false;
                }

                _hasProcessExited = true;
                _exitCode ??= _process.ExitCode;
                return true;
            }
        }

        public int? ExitCode => HasExited ? _exitCode : null;

        public void AttachWatchdogLease(WatchdogRegistration? lease) => _watchdogLease = lease;

        public void BeginOutputCapture()
        {
            _process.OutputDataReceived += (_, e) => CaptureOutput("out", e.Data);
            _process.ErrorDataReceived += (_, e) => CaptureOutput("err", e.Data);
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public async Task ConnectAndWaitReadyAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadlineCts.CancelAfter(timeout);

            var client = await ConnectPipeWithRetryAsync(deadlineCts.Token).ConfigureAwait(false);
            while (true)
            {
                if (_process.HasExited)
                {
                    throw new InvalidOperationException(
                        $"Isolated test host exited prematurely with code {_process.ExitCode}.\n{GetProcessOutputTail()}");
                }

                var status = await client.GetStatusAsync(new GetTestHostStatusRequest(), deadlineCts.Token).ConfigureAwait(false);
                if (status.IsReady)
                {
                    return;
                }

                await Task.Delay(100, deadlineCts.Token).ConfigureAwait(false);
            }
        }

        public string GetProcessOutputTail()
        {
            lock (_outputGate)
            {
                return string.Join(Environment.NewLine, _outputLines);
            }
        }

        public async Task<ModTestHostStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            var client = RequireClient();
            var response = await client.GetStatusAsync(new GetTestHostStatusRequest(), cancellationToken).ConfigureAwait(false);
            var pid = _process.HasExited ? -1 : _process.Id;

            return new ModTestHostStatus(
                SessionId,
                pid,
                response.IsHeadless,
                response.IsReady,
                response.IsRestartRequired,
                ProfileDirectory,
                LogFilePath,
                ProcessLogPath,
                Enum.TryParse<ModLaunchMode>(response.LaunchMode, out var mode) ? mode : ModLaunchMode.Normal,
                response.Mods
                    .Select(static m => new ModTestHostModInfo(
                        m.Id,
                        m.Version,
                        m.SourceId,
                        m.IsEnabled,
                        Enum.TryParse<ModState>(m.State, out var state) ? state : ModState.Inactive,
                        Enum.TryParse<ModSkipReason>(m.SkipReason, out var skip) ? skip : null,
                        m.Diagnostics))
                    .ToArray(),
                response.Diagnostics);
        }

        public Task<ModTestHostOperationOutcome> ImportOrReloadModAsync(
            string packageOrDirectoryPath,
            CancellationToken cancellationToken = default
        ) => ManageModCoreAsync("import", packageOrDirectoryPath, shouldCascade: false, cancellationToken);

        public Task<ModTestHostOperationOutcome> SetModEnabledAsync(
            string modId,
            bool isEnabled,
            bool shouldCascade = false,
            CancellationToken cancellationToken = default
        ) => ManageModCoreAsync(isEnabled ? "enable" : "disable", modId, shouldCascade, cancellationToken);

        public Task<ModTestHostOperationOutcome> UninstallModAsync(
            string modId,
            bool shouldCascade = false,
            CancellationToken cancellationToken = default
        ) => ManageModCoreAsync("uninstall", modId, shouldCascade, cancellationToken);

        public async Task<IReadOnlyList<ModTestHostWindowInfo>> ListWindowsAsync(CancellationToken cancellationToken = default)
        {
            var client = RequireClient();
            var response = await client.ListWindowsAsync(new TestHostListWindowsRequest(), cancellationToken).ConfigureAwait(false);
            return response.Windows
                .Select(static w => new ModTestHostWindowInfo(w.WindowId, w.Title, w.TypeName, w.IsVisible, w.IsActive, w.Width, w.Height))
                .ToArray();
        }

        public async Task<ModTestHostNavigationOutcome> OpenPageAsync(
            string routeOrTitle,
            CancellationToken cancellationToken = default
        )
        {
            var client = RequireClient();
            var response = await client.OpenPageAsync(new TestHostOpenPageRequest { RouteOrTitle = routeOrTitle }, cancellationToken)
                .ConfigureAwait(false);
            return new ModTestHostNavigationOutcome(response.IsSuccess, response.WindowId, response.ResolvedRoute, response.Message);
        }

        public async Task<ModTestHostVisualNode?> GetVisualTreeAsync(
            string? windowId = null,
            int maxDepth = 10,
            int maxNodes = 250,
            CancellationToken cancellationToken = default
        )
        {
            var client = RequireClient();
            var response = await client.GetVisualTreeAsync(
                    new TestHostVisualTreeRequest
                    {
                        WindowId = windowId,
                        MaxDepth = maxDepth,
                        MaxNodes = maxNodes
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            return response.Root is null ? null : MapNode(response.Root);
        }

        public async Task<ModTestHostScreenshot> CaptureScreenshotAsync(
            string? windowId = null,
            CancellationToken cancellationToken = default
        )
        {
            var client = RequireClient();
            var response = await client.CaptureScreenshotAsync(
                    new TestHostScreenshotRequest { WindowId = windowId },
                    cancellationToken)
                .ConfigureAwait(false);
            return new ModTestHostScreenshot(response.WindowId, response.Width, response.Height, response.PngBytes);
        }

        public async Task<ModTestHostInteractionOutcome> InteractUiAsync(
            ModTestHostInteractionRequest request,
            CancellationToken cancellationToken = default
        )
        {
            ArgumentNullException.ThrowIfNull(request);
            var client = RequireClient();
            var actionName = request.Action switch
            {
                ModTestHostUiAction.Click => "click",
                ModTestHostUiAction.InputText => "input_text",
                _ => throw new ArgumentOutOfRangeException(nameof(request))
            };

            var response = await client.InteractUiAsync(
                    new TestHostInteractRequest
                    {
                        Action = actionName,
                        WindowId = request.WindowId,
                        TargetName = request.TargetName,
                        TargetText = request.TargetText,
                        X = request.X,
                        Y = request.Y,
                        Text = request.Text
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            return new ModTestHostInteractionOutcome(response.IsSuccess, response.MatchedControl, response.Message);
        }

        public async Task ShutdownAsync(CancellationToken cancellationToken = default)
        {
            if (_hasProcessExited)
            {
                return;
            }

            if (!_process.HasExited && _client is not null)
            {
                try
                {
                    await _client.ShutdownAsync(new TestHostShutdownRequest(), cancellationToken).ConfigureAwait(false);
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    waitCts.CancelAfter(TimeSpan.FromSeconds(8));
                    await _process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    Kill();
                }
            }
            else if (!_process.HasExited)
            {
                Kill();
            }
        }

        public void Kill()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore race when process exits concurrently.
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            _onDisposed(SessionId);

            await ShutdownAsync(CancellationToken.None).ConfigureAwait(false);

            if (_connection is not null)
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
            }

            if (_pipe is not null)
            {
                await _pipe.DisposeAsync().ConfigureAwait(false);
            }

            if (_watchdogLease is not null)
            {
                await _watchdogLease.DisposeAsync().ConfigureAwait(false);
            }

            if (_process.HasExited)
            {
                _exitCode ??= _process.ExitCode;
            }
            _hasProcessExited = true;
            _process.Dispose();

            lock (_outputGate)
            {
                _processLogWriter?.Dispose();
                _processLogWriter = null;
            }

            if (_ownsProfileDir && Directory.Exists(ProfileDirectory))
            {
                try
                {
                    Directory.Delete(ProfileDirectory, recursive: true);
                }
                catch
                {
                    // Best-effort temp profile cleanup.
                }
            }
        }

        private async Task<ModTestHostOperationOutcome> ManageModCoreAsync(
            string action,
            string target,
            bool shouldCascade,
            CancellationToken cancellationToken
        )
        {
            var client = RequireClient();
            var response = await client.ManageModAsync(
                    new TestHostManageModRequest
                    {
                        Action = action,
                        Target = target,
                        ShouldCascade = shouldCascade
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            var status = Enum.TryParse<ModOperationStatus>(response.Status, out var parsed)
                ? parsed
                : ModOperationStatus.Failed;
            return new ModTestHostOperationOutcome(response.IsSuccess, status, response.Message, response.Diagnostics);
        }

        private async Task<ModTestHostRpcClient> ConnectPipeWithRetryAsync(CancellationToken cancellationToken)
        {
            var identity = ModTestHostIdentity.CreateCurrent(RpcPeerNames.ModTestHostClient);
            var pipe = new NamedPipeClientStream(
                ".",
                _pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);

            try
            {
                while (true)
                {
                    if (_process.HasExited)
                    {
                        throw new InvalidOperationException(
                            $"Isolated test host exited before opening control pipe (exit code {_process.ExitCode}).\n{GetProcessOutputTail()}");
                    }

                    try
                    {
                        await pipe.ConnectAsync(300, cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    catch (TimeoutException)
                    {
                    }
                    catch (FileNotFoundException)
                    {
                        await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                    }
                }

                var connection = new RpcConnection(
                    pipe,
                    isServer: false,
                    new RpcConnectionOptions
                    {
                        MaximumFramePayloadBytes = MaximumFrameBytes,
                        MaximumQueuedFrames = 16
                    });
                connection.Start(CancellationToken.None);

                var handshake = await connection.PerformHandshakeAsync(
                        new RpcHandshake
                        {
                            AssemblyInformationalVersion = identity.AssemblyInformationalVersion,
                            Role = identity.WireName,
                            ProcessId = identity.ProcessId,
                            DesktopSessionId = identity.DesktopSessionId
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                RpcHandshakeValidator.ValidateAcceptedPeer(handshake, RpcPeerNames.ModTestHostServer, identity);

                _pipe = pipe;
                _connection = connection;
                _client = new ModTestHostRpcClient(connection);
                return _client;
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private ModTestHostRpcClient RequireClient()
        {
            if (_process.HasExited)
            {
                throw new InvalidOperationException(
                    $"Isolated test host exited with code {_process.ExitCode}.\n{GetProcessOutputTail()}");
            }

            return _client ?? throw new InvalidOperationException("Isolated test host RPC connection is not established.");
        }

        private void CaptureOutput(string streamName, string? line)
        {
            if (line is null) return;

            var formattedLine = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] [{streamName}] {line}";
            lock (_outputGate)
            {
                while (_outputLines.Count >= MaxCapturedOutputLines)
                {
                    _outputLines.Dequeue();
                }

                _outputLines.Enqueue($"[{streamName}] {line}");
                try
                {
                    _processLogWriter?.WriteLine(formattedLine);
                }
                catch
                {
                    // Ignore transient or disposal write failures during output capture.
                }
            }
        }

        private static ModTestHostVisualNode MapNode(TestHostVisualNodeWire wire) => new(
            wire.ControlType,
            wire.Name,
            wire.Text,
            wire.IsVisible,
            wire.IsEnabled,
            wire.X,
            wire.Y,
            wire.Width,
            wire.Height,
            wire.Children.Select(MapNode).ToArray());
    }
}
