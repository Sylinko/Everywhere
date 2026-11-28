using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Everywhere.Common;
using Everywhere.Modding;
using Everywhere.Modding.TestHost;
using Everywhere.ProcessIsolation.Hosting;
using Everywhere.ProcessIsolation.Rpc;
using Microsoft.Extensions.DependencyInjection;
using ShadUI;

namespace Everywhere.ProcessIsolation.ModTestHost;

/// <summary>
/// Hosts the <see cref="IModTestHostRpc"/> NamedPipe endpoint inside an isolated test host instance.
/// </summary>
public sealed class ModTestHostRpcServer : IModTestHostRpc, IAsyncInitializer, IAsyncDisposable
{
    private const int MaximumFrameBytes = 32 * 1024 * 1024;

    private readonly IServiceProvider _serviceProvider;
    private readonly ModTestHostRuntimeOptions _runtimeOptions;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task? _acceptLoopTask;

    /// <summary>
    /// Initializes a new <see cref="ModTestHostRpcServer"/> bound to the isolated instance services.
    /// </summary>
    public ModTestHostRpcServer(
        IServiceProvider serviceProvider,
        ModTestHostRuntimeOptions runtimeOptions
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
    public ValueTask<TestHostStatusResponse> GetStatusAsync(
        GetTestHostStatusRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var modManager = _serviceProvider.GetService<IModManager>();
        var mods = modManager?.InstalledMods
            .Select(static m => new TestHostModSnapshotWire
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
            new TestHostStatusResponse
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
    public async ValueTask<TestHostModOperationResponse> ManageModAsync(
        TestHostManageModRequest request,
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
                return new TestHostModOperationResponse
                {
                    IsSuccess = false,
                    Status = nameof(ModOperationStatus.Failed),
                    Message = $"Unsupported mod management action '{request.Action}'."
                };
            }
        }

        var isSuccess = result.Status is ModOperationStatus.Applied or ModOperationStatus.RestartRequired;
        return new TestHostModOperationResponse
        {
            IsSuccess = isSuccess,
            Status = result.Status.ToString(),
            Message = result.Message,
            Diagnostics = result.Diagnostics.Select(static d => $"{d.ModId}: {d.Code}: {d.Detail}").ToList()
        };
    }

    /// <inheritdoc />
    public async ValueTask<TestHostWindowsResponse> ListWindowsAsync(
        TestHostListWindowsRequest request,
        CancellationToken cancellationToken = default
    )
    {
        await _readyTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var windows = GetWindowsCore();
                return new TestHostWindowsResponse
                {
                    Windows = windows
                        .Select(static (w, index) => new TestHostWindowWire
                        {
                            WindowId = GetWindowId(w, index),
                            Title = w.Title ?? w.GetType().Name,
                            TypeName = w.Content?.GetType().Name ?? w.GetType().Name,
                            IsVisible = w.IsVisible,
                            IsActive = w.IsActive,
                            Width = (int)Math.Round(w.Bounds.Width > 0 ? w.Bounds.Width : w.Width),
                            Height = (int)Math.Round(w.Bounds.Height > 0 ? w.Bounds.Height : w.Height)
                        })
                        .ToList()
                };
            })
            .GetTask()
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<TestHostOpenPageResponse> OpenPageAsync(
        TestHostOpenPageRequest request,
        CancellationToken cancellationToken = default
    )
    {
        await _readyTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.RouteOrTitle))
        {
            return new TestHostOpenPageResponse
            {
                IsSuccess = false,
                Message = "RouteOrTitle must not be empty."
            };
        }

        var outcome = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var app = Application.Current as App;
                if (app is null)
                {
                    return new TestHostOpenPageResponse { IsSuccess = false, Message = "Application shell is unavailable." };
                }

                var window = app.ShowIsolatedMainWindow();
                var mainViewModel = _serviceProvider.GetRequiredService<MainViewModel>();
                var query = request.RouteOrTitle.Trim();

                var matched = FindMatchingNavigationItem(mainViewModel.Items, query);
                if (matched is not null)
                {
                    mainViewModel.NavigateTo(matched.Tag as string ?? matched.Route ?? query);
                }
                else
                {
                    mainViewModel.NavigateTo(query);
                }

                var resolved = matched?.Tag as string ??
                    matched?.Route?.GetType().FullName ??
                    mainViewModel.SelectedItem?.Tag as string ??
                    mainViewModel.SelectedItem?.Route?.GetType().Name;

                var windowId = window is not null ? GetWindowId(window, 0) : null;
                if (matched is null && !query.Contains('/'))
                {
                    return new TestHostOpenPageResponse
                    {
                        IsSuccess = false,
                        WindowId = windowId,
                        ResolvedRoute = resolved,
                        Message = $"No navigation item matched '{query}'."
                    };
                }

                return new TestHostOpenPageResponse
                {
                    IsSuccess = true,
                    WindowId = windowId,
                    ResolvedRoute = resolved,
                    Message = $"Navigated to '{resolved ?? query}'."
                };
            })
            .GetTask()
            .ConfigureAwait(false);

        // Allow view data-context attachment and async visual binding to settle before inspection or screenshot.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background).GetTask().ConfigureAwait(false);
        await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    /// <inheritdoc />
    public async ValueTask<TestHostVisualTreeResponse> GetVisualTreeAsync(
        TestHostVisualTreeRequest request,
        CancellationToken cancellationToken = default
    )
    {
        await _readyTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        var maxDepth = Math.Clamp(request.MaxDepth, 1, 32);
        var maxNodes = Math.Clamp(request.MaxNodes, 10, 2000);

        return await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var window = ResolveOrOpenTargetWindow(request.WindowId);
                if (window is null)
                {
                    return new TestHostVisualTreeResponse { Root = null };
                }

                EnsureLayoutMeasured(window);
                var remainingBudget = maxNodes;
                var root = BuildVisualTreeNode(window, depth: 0, maxDepth, ref remainingBudget);
                return new TestHostVisualTreeResponse { Root = root };
            })
            .GetTask()
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<TestHostScreenshotResponse> CaptureScreenshotAsync(
        TestHostScreenshotRequest request,
        CancellationToken cancellationToken = default
    )
    {
        await _readyTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var window = ResolveOrOpenTargetWindow(request.WindowId)
                    ?? throw new InvalidOperationException("No window is available to capture.");

                EnsureLayoutMeasured(window);
                var width = Math.Max(1, (int)Math.Ceiling(window.Bounds.Width > 0 ? window.Bounds.Width : window.Width));
                var height = Math.Max(1, (int)Math.Ceiling(window.Bounds.Height > 0 ? window.Bounds.Height : window.Height));

                using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
                bitmap.Render(window);

                using var ms = new MemoryStream();
                bitmap.Save(ms, PngBitmapEncoderOptions.Default);

                return new TestHostScreenshotResponse
                {
                    WindowId = GetWindowId(window, 0),
                    Width = width,
                    Height = height,
                    PngBytes = ms.ToArray()
                };
            })
            .GetTask()
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<TestHostInteractResponse> InteractUiAsync(
        TestHostInteractRequest request,
        CancellationToken cancellationToken = default
    )
    {
        await _readyTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        var outcome = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var window = ResolveOrOpenTargetWindow(request.WindowId);
                if (window is null)
                {
                    return new TestHostInteractResponse
                    {
                        IsSuccess = false,
                        Message = "No target window is open."
                    };
                }

                EnsureLayoutMeasured(window);
                var target = FindTargetControl(window, request.TargetName, request.TargetText, request.X, request.Y);
                if (target is null)
                {
                    return new TestHostInteractResponse
                    {
                        IsSuccess = false,
                        Message = "No matching visible enabled control was found."
                    };
                }

                var label = DescribeControl(target);
                switch (request.Action.Trim().ToLowerInvariant())
                {
                    case "click":
                    {
                        if (target is ToggleButton toggleButton)
                        {
                            toggleButton.IsChecked = !(toggleButton.IsChecked ?? false);
                        }
                        else if (target is Button button)
                        {
                            if (button.Command is { } command && command.CanExecute(button.CommandParameter))
                            {
                                command.Execute(button.CommandParameter);
                            }
                            else
                            {
                                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            }
                        }
                        else
                        {
                            target.Focus();
                        }

                        return new TestHostInteractResponse
                        {
                            IsSuccess = true,
                            MatchedControl = label,
                            Message = $"Clicked {label}."
                        };
                    }
                    case "input_text":
                    {
                        if (target is TextBox textBox)
                        {
                            textBox.Focus();
                            textBox.Text = request.Text ?? string.Empty;
                            return new TestHostInteractResponse
                            {
                                IsSuccess = true,
                                MatchedControl = label,
                                Message = $"Set text on {label}."
                            };
                        }

                        return new TestHostInteractResponse
                        {
                            IsSuccess = false,
                            MatchedControl = label,
                            Message = $"Control '{label}' does not accept text input."
                        };
                    }
                    default:
                    {
                        return new TestHostInteractResponse
                        {
                            IsSuccess = false,
                            MatchedControl = label,
                            Message = $"Unsupported UI action '{request.Action}'."
                        };
                    }
                }
            })
            .GetTask()
            .ConfigureAwait(false);

        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background).GetTask().ConfigureAwait(false);
        return outcome;
    }

    /// <inheritdoc />
    public ValueTask<RpcAck> ShutdownAsync(
        TestHostShutdownRequest request,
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
        var identity = ModTestHostIdentity.CreateCurrent(RpcPeerNames.ModTestHostServer);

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
                        RpcHandshakeValidator.Validate(handshake, RpcPeerNames.ModTestHostClient, identity)));
                ModTestHostRpcBinding.Bind(connection, this);
                connection.Start(_lifetime.Token);
                await connection.Completion.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (!_lifetime.IsCancellationRequested)
            {
                Serilog.Log.Logger.Error(ex, "Isolated test host RPC connection failed.");
            }
        }
    }

    private static IReadOnlyList<Window> GetWindowsCore() =>
        Application.Current is App app ? app.GetOpenWindows() : [];

    private Window? ResolveOrOpenTargetWindow(string? windowId)
    {
        var windows = GetWindowsCore();
        if (!string.IsNullOrWhiteSpace(windowId))
        {
            for (var i = 0; i < windows.Count; i++)
            {
                if (string.Equals(GetWindowId(windows[i], i), windowId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(windows[i].Title, windowId, StringComparison.OrdinalIgnoreCase))
                {
                    return windows[i];
                }
            }
        }

        if (windows.Count > 0)
        {
            return windows[0];
        }

        return Application.Current is App app ? app.ShowIsolatedMainWindow() : null;
    }

    private static string GetWindowId(Window window, int index) =>
        $"{window.Content?.GetType().Name ?? window.GetType().Name}#{index}";

    private static void EnsureLayoutMeasured(Window window)
    {
        if (double.IsNaN(window.Width) || window.Width <= 0)
        {
            window.Width = 1280;
        }

        if (double.IsNaN(window.Height) || window.Height <= 0)
        {
            window.Height = 800;
        }

        window.Measure(new Size(window.Width, window.Height));
        window.Arrange(new Rect(0, 0, window.Width, window.Height));
        window.UpdateLayout();
    }

    private static NavigationBarItem? FindMatchingNavigationItem(IEnumerable items, string query)
    {
        foreach (var entry in items)
        {
            if (entry is not NavigationBarItem item) continue;

            var tag = item.Tag as string;
            var routeType = item.Route?.GetType();
            var contentText = item.Content?.ToString();

            if (string.Equals(tag, query, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(routeType?.Name, query, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(routeType?.FullName, query, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(contentText, query, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }

            if (item.Children.Count > 0 && FindMatchingNavigationItem(item.Children, query) is { } child)
            {
                return child;
            }
        }

        return null;
    }

    private static TestHostVisualNodeWire BuildVisualTreeNode(
        Visual visual,
        int depth,
        int maxDepth,
        ref int remainingBudget
    )
    {
        remainingBudget--;
        var control = visual as Control;
        var children = new List<TestHostVisualNodeWire>();

        if (depth < maxDepth && remainingBudget > 0)
        {
            foreach (var child in visual.GetVisualChildren())
            {
                if (remainingBudget <= 0) break;
                children.Add(BuildVisualTreeNode(child, depth + 1, maxDepth, ref remainingBudget));
            }
        }

        return new TestHostVisualNodeWire
        {
            ControlType = visual.GetType().Name,
            Name = control?.Name ?? AutomationProperties.GetAutomationId(visual),
            Text = ExtractControlText(visual),
            IsVisible = visual.IsVisible,
            IsEnabled = (visual as InputElement)?.IsEnabled ?? true,
            X = visual.Bounds.X,
            Y = visual.Bounds.Y,
            Width = visual.Bounds.Width,
            Height = visual.Bounds.Height,
            Children = children
        };
    }

    private static string? ExtractControlText(Visual visual) => visual switch
    {
        TextBlock textBlock when !string.IsNullOrWhiteSpace(textBlock.Text) => textBlock.Text,
        TextBox textBox when !string.IsNullOrWhiteSpace(textBox.Text) => textBox.Text,
        ContentControl contentControl when contentControl.Content is string s && !string.IsNullOrWhiteSpace(s) => s,
        HeaderedContentControl headered when headered.Header is string h && !string.IsNullOrWhiteSpace(h) => h,
        _ => null
    };

    private static Control? FindTargetControl(
        Window window,
        string? targetName,
        string? targetText,
        double? x,
        double? y
    )
    {
        if (x.HasValue && y.HasValue)
        {
            foreach (var hitVisual in window.GetVisualsAt(new Point(x.Value, y.Value)))
            {
                for (Visual? current = hitVisual; current is not null; current = current.GetVisualParent())
                {
                    if (current is Control c && c is { IsVisible: true, IsEnabled: true } && c is Button or TextBox)
                    {
                        return c;
                    }
                }
            }
        }

        foreach (var descendant in window.GetVisualDescendants())
        {
            if (descendant is not Control control || !control.IsVisible || !control.IsEnabled)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(targetName) &&
                (string.Equals(control.Name, targetName, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(AutomationProperties.GetAutomationId(control), targetName, StringComparison.OrdinalIgnoreCase)))
            {
                return control;
            }

            if (!string.IsNullOrWhiteSpace(targetText) &&
                ExtractControlText(control)?.Contains(targetText, StringComparison.OrdinalIgnoreCase) == true)
            {
                return control;
            }
        }

        return null;
    }

    private static string DescribeControl(Control control)
    {
        var name = control.Name ?? ExtractControlText(control);
        return string.IsNullOrWhiteSpace(name) ? control.GetType().Name : $"{control.GetType().Name}({name})";
    }
}
