using Avalonia.Threading;
using Everywhere.Common;
using Everywhere.Modding;
using Everywhere.Modding.DevHost;
using Everywhere.ProcessIsolation.Hosting;
using Everywhere.ProcessIsolation.Rpc;
using Microsoft.Extensions.DependencyInjection;

namespace Everywhere.ProcessIsolation.ModDevHost;

/// <summary>
/// Hosts the <see cref="IModDevHostRpc"/> NamedPipe endpoint inside an isolated dev host instance.
/// </summary>
public sealed class ModDevHostRpcServer : IModDevHostRpc, IAsyncInitializer, IAsyncDisposable
{
    private const int MaximumFrameBytes = 32 * 1024 * 1024;

    private readonly IServiceProvider _serviceProvider;
    private readonly ModDevHostRuntimeOptions _runtimeOptions;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task? _acceptLoopTask;

    /// <summary>
    /// Initializes a new <see cref="ModDevHostRpcServer"/> bound to the isolated instance services.
    /// </summary>
    public ModDevHostRpcServer(
        IServiceProvider serviceProvider,
        ModDevHostRuntimeOptions runtimeOptions
    )
    {
        _serviceProvider = serviceProvider;
        _runtimeOptions = runtimeOptions;
    }

    /// <inheritdoc />
    static AsyncInitializerIndex IAsyncInitializer.Index => AsyncInitializerIndex.MainHostControl;

    /// <inheritdoc />
    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_runtimeOptions.ControlPipeName))
        {
            return Task.CompletedTask;
        }

        _acceptLoopTask ??= Task.Run(() => RunAcceptLoopAsync(_runtimeOptions.ControlPipeName), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Signals that the isolated Avalonia application shell and initial mods are ready.
    /// </summary>
    public void NotifyApplicationReady() => _readyTcs.TrySetResult();

    /// <inheritdoc />
    public ValueTask<DevHostStatusResponse> GetStatusAsync(
        GetDevHostStatusRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var modManager = _serviceProvider.GetService<IModManager>();
        var mods = modManager?.InstalledMods
            .Select(static m => new DevHostModSnapshotWire
            {
                Id = m.Id,
                Version = m.Version,
                SourceId = m.SourceId,
                IsEnabled = m.IsEnabled,
                State = m.State.ToString(),
                SkipReason = m.SkipReason?.ToString(),
                Diagnostics = m.Diagnostics.Select(static d => $"{d.Code}: {d.Detail}").ToList()
            })
            .ToList() ?? [];

        var diagnostics = modManager?.RestartDiagnostics
            .Select(static d => $"{d.ModId}: {d.Code}: {d.Detail}")
            .ToList() ?? [];

        return ValueTask.FromResult(
            new DevHostStatusResponse
            {
                IsReady = _readyTcs.Task.IsCompletedSuccessfully,
                IsHeadless = _runtimeOptions.IsHeadless,
                IsRestartRequired = modManager?.IsRestartRequired ?? false,
                LaunchMode = modManager?.LaunchMode.ToString() ?? string.Empty,
                Mods = mods,
                Diagnostics = diagnostics
            });
    }

    /// <inheritdoc />
    public async ValueTask<DevHostModOperationResponse> ManageModAsync(
        DevHostManageModRequest request,
        CancellationToken cancellationToken = default
    )
    {
        await _readyTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        var modManager = _serviceProvider.GetRequiredService<IModManager>();

        ModOperationResult result;
        switch (request.Action.Trim().ToLowerInvariant())
        {
            case "import":
            {
                var target = Path.GetFullPath(request.Target.Trim().Trim('"'));
                result = Directory.Exists(target) ?
                    await modManager.ImportDirectoryAsync(target, cancellationToken).ConfigureAwait(false) :
                    await modManager.ImportZipAsync(target, cancellationToken).ConfigureAwait(false);
                break;
            }
            case "reload":
            {
                result = await modManager.ReloadLocalDirectoryAsync(request.Target, cancellationToken).ConfigureAwait(false);
                break;
            }
            case "enable":
            {
                result = await modManager.SetEnabledAsync(
                        request.Target,
                        isEnabled: true,
                        shouldCascadeDependents: request.ShouldCascade,
                        shouldCascadeDependencies: request.ShouldCascade,
                        cancellationToken)
                    .ConfigureAwait(false);
                break;
            }
            case "disable":
            {
                result = await modManager.SetEnabledAsync(
                        request.Target,
                        isEnabled: false,
                        shouldCascadeDependents: request.ShouldCascade,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                break;
            }
            case "uninstall":
            {
                result = await modManager.UninstallAsync(
                        request.Target,
                        shouldDeleteData: false,
                        shouldCascadeDependents: request.ShouldCascade,
                        shouldRemoveOrphanDependencies: true,
                        cancellationToken)
                    .ConfigureAwait(false);
                break;
            }
            default:
            {
                return new DevHostModOperationResponse
                {
                    IsSuccess = false,
                    Status = nameof(ModOperationStatus.Failed),
                    Message = $"Unsupported mod management action '{request.Action}'.",
                    MessageKey = new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_Diagnostic_Generic,
                        new DirectLocaleKey(request.Action))
                };
            }
        }

        var isSuccess = result.Status is ModOperationStatus.Applied or ModOperationStatus.RestartRequired;
        return new DevHostModOperationResponse
        {
            IsSuccess = isSuccess,
            Status = result.Status.ToString(),
            Message = result.Message,
            Diagnostics = result.Diagnostics.Select(static d => $"{d.ModId}: {d.Code}: {d.Detail}").ToList(),
            MessageKey = ModDiagnosticFormatter.CreateOperationMessageKey(result)
        };
    }

    /// <inheritdoc />
    public ValueTask<RpcAck> ShutdownAsync(
        DevHostShutdownRequest request,
        CancellationToken cancellationToken = default
    )
    {
        if (Application.Current is App app)
        {
            Dispatcher.UIThread.Post(() => app.Shutdown());
        }

        return ValueTask.FromResult(default(RpcAck));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        if (_acceptLoopTask is not null)
        {
            try
            {
                await _acceptLoopTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _lifetime.Dispose();
    }

    private async Task RunAcceptLoopAsync(string pipeName)
    {
        var identity = ModDevHostIdentity.CreateCurrent(RpcPeerNames.ModDevHostServer);

        while (!_lifetime.IsCancellationRequested)
        {
            await using var serverPipe = NamedPipeEndpoint.CreateServer(pipeName);
            try
            {
                await serverPipe.WaitForConnectionAsync(_lifetime.Token).ConfigureAwait(false);

                // Endpoint access is gated by NamedPipeEndpoint's current-user DACL, the unguessable per-session
                // pipe name, and RpcHandshakeValidator (exact Everywhere.Core build, desktop session, and peer role).
                // Image-path verification is intentionally skipped so test runners (testhost.exe) can drive Everywhere.exe.

                await using var connection = new RpcConnection(
                    serverPipe,
                    isServer: true,
                    new RpcConnectionOptions
                    {
                        LeaveOpen = true,
                        MaximumFramePayloadBytes = MaximumFrameBytes,
                        MaximumQueuedFrames = 16
                    });
                connection.RegisterRequestHandler<RpcHandshake, RpcHandshakeAck>(
                    RpcProtocolConstants.HandshakeOperationId,
                    (handshake, _) => ValueTask.FromResult(
                        RpcHandshakeValidator.Validate(handshake, RpcPeerNames.ModDevHostClient, identity)));
                ModDevHostRpcBinding.Bind(connection, this);
                connection.Start(_lifetime.Token);
                await connection.Completion.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (!_lifetime.IsCancellationRequested)
            {
                Serilog.Log.Logger.Error(ex, "Isolated dev host RPC connection failed.");
            }
        }
    }
}
