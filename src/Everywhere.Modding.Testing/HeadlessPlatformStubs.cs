using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Pipes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Everywhere.Chat.Links;
using Everywhere.Chat.Plugins;
using Everywhere.Cloud;
using Everywhere.Collections;
using Everywhere.Common;
using Everywhere.Common.Notification;
using Everywhere.I18N;
using Everywhere.Interop;
using Everywhere.ProcessIsolation.Automation;
using Everywhere.ProcessIsolation.Rpc;

namespace Everywhere.Modding.Testing;

internal sealed class HeadlessNamedPipePeerVerifier : INamedPipePeerVerifier
{
    public void VerifyClient(NamedPipeServerStream stream)
    {
    }

    public void VerifyServer(NamedPipeClientStream stream)
    {
    }
}

internal sealed class HeadlessWindowHelper : IWindowHelper
{
    public void SetWindowProperties(Window window, WindowInputMode? inputMode = null, bool? hitTestVisible = null, WindowLayer? layer = null)
    {
    }

    public bool TryPrepareInput(Window window) => false;

    public IWindowInputCapture? TryCaptureInput(Window window) => null;

    public void RaiseWindow(Window window)
    {
    }

    public bool GetEffectiveVisible(Window window) => window.IsVisible;

    public bool? IsRegionCovered(Window window, PixelRect bounds) => null;

    public void SetCloaked(Window window, bool cloaked)
    {
    }

    public bool AnyModelDialogOpened(Window window) => false;

    public void RequestUserAttention(Window window)
    {
    }

    public bool BringToForeground(Window window) => false;

    public double SetCornerRadius(Window window, double radius) => radius;

    public void InitializeWindow(Window window)
    {
    }

    public bool TryGetRestoredBounds(
        Window window,
        out PixelPoint position,
        out Size clientSize,
        out WindowState nativeWindowState)
    {
        position = default;
        clientSize = default;
        nativeWindowState = window.WindowState;
        return false;
    }

    public bool TrySetRestoredBounds(Window window, PixelPoint normalPosition, Size normalClientSize) => false;
}

internal sealed class HeadlessNativeHelper : INativeHelper
{
    public bool IsInstalled => false;

    public bool IsStartupEnabled { get; set; }

    public bool IsLowDataModeActive => false;

    public bool GetKeyState(KeyModifiers keyModifiers) => false;

    public Task<bool> ShowDesktopNotificationAsync(string message, string? title = null) => Task.FromResult(false);

    public void OpenFileLocation(string fullPath)
    {
    }

    public Task MoveToTrashAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public NativeApplicationInfo? GetApplicationInfo(string identityOrPath) => null;

    public NativeApplicationInfo? GetApplicationInfo(int processId) => null;

    public Bitmap? GetApplicationIcon(string? path) => null;
}

internal sealed class HeadlessScreenSelectionService : IScreenSelectionService
{
    public Task<RemoteVisualAnchor?> PickApplicationWindowAsync(
        IHostedVisualContext visualContext,
        CancellationToken cancellationToken = default
    ) => Task.FromResult<RemoteVisualAnchor?>(null);

    public Task<RemoteVisualAnchor?> PickVisualElementAsync(
        IHostedVisualContext visualContext,
        ScreenSelectionMode? initialMode,
        CancellationToken cancellationToken = default
    ) => Task.FromResult<RemoteVisualAnchor?>(null);

    public Task<Bitmap?> TakeScreenshotAsync(
        IHostedVisualContext visualContext,
        ScreenSelectionMode? initialMode,
        CancellationToken cancellationToken = default
    ) => Task.FromResult<Bitmap?>(null);
}

internal sealed class HeadlessOverlayInputWatcher : IOverlayInputWatcher
{
    public bool IsSupported => false;

    public PixelPoint? PointerPosition => null;

    public IOverlayInputWatch Watch(PixelRect bounds, Action onDismiss, Action<PixelPoint> onPointerMoved) =>
        new NoOpOverlayInputWatch();

    private sealed class NoOpOverlayInputWatch : IOverlayInputWatch
    {
        public void Update(PixelRect bounds, IReadOnlyList<PixelRect>? popupBounds = null, IWindowInputCapture? inputCapture = null)
        {
        }

        public void Dispose()
        {
        }
    }
}

internal sealed class HeadlessLinkFileOperations : ILinkFileOperations
{
    public Task<ChatLinkOperationStatus> OpenDirectoryAsync(string path, TopLevel owner, CancellationToken cancellationToken) =>
        Task.FromResult(ChatLinkOperationStatus.Unavailable);

    public Task<ChatLinkOperationStatus> RevealItemAsync(string path, bool isDirectory, TopLevel owner, CancellationToken cancellationToken) =>
        Task.FromResult(ChatLinkOperationStatus.Unavailable);

    public Task<ChatLinkOperationStatus> OpenFileWithAsync(string path, TopLevel owner, CancellationToken cancellationToken) =>
        Task.FromResult(ChatLinkOperationStatus.Unavailable);
}

internal sealed class HeadlessPlatformUpdateHandler : IPlatformUpdateHandler
{
    public Task ExecuteUpdateAsync(string assetPath, CancellationToken cancellationToken) => Task.CompletedTask;

    public bool TryParseUpdatePackageVersion(string fileName, out SemanticVersion? version)
    {
        version = null;
        return false;
    }
}

internal sealed class HeadlessUpdateReleaseSource : IUpdateReleaseSource
{
    public Task<SoftwareUpdateMetadata> GetReleaseAsync(
        UpdateChannel channel,
        string? fullTag,
        CancellationToken cancellationToken
    ) => Task.FromException<SoftwareUpdateMetadata>(new NotSupportedException("Update discovery is disabled in headless mod tests."));

    public Task<IReadOnlyList<SoftwareUpdateRelease>> GetHistoryAsync(
        UpdateChannel channel,
        CancellationToken cancellationToken
    ) => Task.FromResult<IReadOnlyList<SoftwareUpdateRelease>>([]);

    public SoftwareUpdateMetadata.UpdateAsset ResolveAsset(UpdateChannel channel, string tag, UpdateAssetMetadata asset) =>
        new(asset.Name, asset.Digest, asset.Size, string.Empty, string.Empty);
}

#pragma warning disable CS0067
internal sealed class HeadlessCloudClient : ICloudClient
{
    public UserProfile? UserProfile => null;

    public string? RestoredAccountId => null;

    public SubscriptionInformation? Subscription => null;

    public bool IsSubscriptionLoading => false;

    public IDynamicLocaleKey? SubscriptionErrorKey => null;

    public CloudClientLoginStatus LoginStatus => CloudClientLoginStatus.NotConfigured;

    public IDynamicLocaleKey? LastLoginErrorKey => null;

    public IReadOnlyBindableList<DynamicNotification> Notifications { get; } = new BindableList<DynamicNotification>();

    public event PropertyChangedEventHandler? PropertyChanged;

    public Task LoginAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task LogoutAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task ReloadUserDataAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public DelegatingHandler CreateAuthenticationHandler() => new PassThroughHandler();

    private sealed class PassThroughHandler : DelegatingHandler;
}

internal sealed class HeadlessOfficialModelProvider : IOfficialModelProvider
{
    public OfficialModelCatalog Catalog => OfficialModelCatalog.Empty;

    public bool IsRefreshing => false;

    public OfficialModelCatalogAccessStatus AccessStatus => OfficialModelCatalogAccessStatus.SignInRequired;

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? CatalogChanged;

    public Task RefreshAsync(IExceptionHandler? exceptionHandler = null, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

internal sealed class HeadlessChatSyncService : IChatSyncService
{
    public string? AccountId => null;

    public string? AccountLabel => null;

    public bool IsEnabled { get; set; }

    public ChatSyncSession? Session => null;

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? Changed;
}
#pragma warning restore CS0067

internal sealed class HeadlessChatPluginDisplaySink : IChatPluginDisplaySink
{
    public Task AppendBlockAsync(ChatPluginDisplayBlock block) => Task.CompletedTask;

    public Task AppendBlocksAsync(IEnumerable<ChatPluginDisplayBlock> blocks) => Task.CompletedTask;
}

internal sealed class HeadlessSecretStore : NativeSecretStore
{
    private readonly ConcurrentDictionary<(string Service, string Account), string> _entries = new();

    public override string? GetSecret(string service, string account) =>
        _entries.GetValueOrDefault((service, account));

    public override void SetSecret(string service, string account, string secret) =>
        _entries[(service, account)] = secret;

    public override void DeleteSecret(string service, string account) =>
        _entries.TryRemove((service, account), out _);

    public override IReadOnlyList<string> EnumerateAccounts(string service) =>
    [
        .. _entries.Keys
            .Where(key => string.Equals(key.Service, service, StringComparison.Ordinal))
            .Select(static key => key.Account)
            .Order(StringComparer.Ordinal)
    ];
}
