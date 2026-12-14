using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Everywhere.Authentication;
using Everywhere.Collections;
using Everywhere.Common;
using Everywhere.Common.Notification;
using Everywhere.Configuration;
using Everywhere.Extensions;
using Everywhere.Interop;
using Everywhere.Navigation;
using Microsoft.Extensions.Logging;
using ShadUI.Extensions;
using ZLinq;

namespace Everywhere.Cloud;

/// <summary>
/// Coordinates the Cloud account's browser login, protected session, user data, and authenticated HTTP handlers.
/// Cloud credentials retain their deployed vault format and are isolated from mod credential stores.
/// </summary>
public sealed partial class OAuthCloudClient :
    ObservableObject,
    ICloudClient,
    IAsyncInitializer,
    IUrlProtocolHandler,
    IDisposable
{
    internal const string TransportName = "CloudAuthenticationTransport";
    private const string ServiceName = "com.sylinko.everywhere";
    private const string AuthorizeEndpoint = $"{CloudConstants.AccountBaseUrl}/api/auth/oauth2/authorize";
    private const string UserInfoEndpoint = $"{CloudConstants.AccountBaseUrl}/api/auth/oauth2/userinfo";
    private const string SubscriptionEndpoint = $"{CloudConstants.AccountBaseUrl}/api/subscription";
    private const string RedirectUri = "sylinko-everywhere://callback";
    private const string Scopes = "openid profile email offline_access";

    private static readonly CloudClientLoginStatus SignedOutStatus =
        string.IsNullOrEmpty(CloudConstants.AccountBaseUrl) || string.IsNullOrEmpty(CloudConstants.ClientId)
            ? CloudClientLoginStatus.NotConfigured
            : CloudClientLoginStatus.NotLoggedIn;

    /// <inheritdoc />
    [ObservableProperty]
    public partial UserProfile? UserProfile { get; private set; }

    /// <inheritdoc />
    public string? RestoredAccountId { get; private set; }

    /// <inheritdoc />
    [ObservableProperty]
    public partial SubscriptionInformation? Subscription { get; private set; }

    /// <inheritdoc />
    public bool IsSubscriptionLoading => _subscriptionCancellation is not null;

    /// <inheritdoc />
    [ObservableProperty]
    public partial IDynamicLocaleKey? SubscriptionErrorKey { get; private set; }

    /// <inheritdoc />
    [ObservableProperty]
    public partial CloudClientLoginStatus LoginStatus { get; private set; } = SignedOutStatus;

    /// <inheritdoc />
    [ObservableProperty]
    public partial IDynamicLocaleKey? LastLoginErrorKey { get; private set; }

    /// <inheritdoc />
    public IReadOnlyBindableList<DynamicNotification> Notifications => _notificationManager.Notifications;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<OAuthCloudClient> _logger;
    private readonly CloudSession _session;
    private readonly DynamicNotificationManager _notificationManager = new(new InMemoryKeyValueStorage());
    private readonly SemaphoreSlim _loginLock = new(1, 1);
    private readonly SemaphoreSlim _userDataLock = new(1, 1);
    private readonly Lock _publicationGate = new();
    private readonly Lock _initializeTaskGate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _shutdownToken;

    private InteractiveOAuthFlow? _activeAuthFlow;
    private CancellationTokenSource? _loginCancellation;
    private Task? _initializeTask;

    /// <summary>
    /// Creates the Cloud session and subscribes to application callbacks until disposal.
    /// </summary>
    public OAuthCloudClient(IHttpClientFactory httpClientFactory, ILogger<OAuthCloudClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _shutdownToken = _shutdown.Token;
        var storage = new VaultProtectedStorage(
            ServiceName,
            Path.Combine(RuntimeConstants.WritableFolderPath, "authentication", "cloud"));
        _session = new CloudSession(storage, httpClientFactory);
        _session.Changed += HandleSessionChanged;
    }

    private static bool IsAccountConfigured() =>
        Uri.TryCreate(CloudConstants.AccountBaseUrl, UriKind.Absolute, out var endpoint) &&
        endpoint.Scheme == Uri.UriSchemeHttps &&
        !string.IsNullOrWhiteSpace(CloudConstants.ClientId);

    /// <inheritdoc />
    public async Task LoginAsync(CancellationToken cancellationToken)
    {
        var expected = _session.Snapshot.Lifetime;
        await _loginLock.WaitAsync(cancellationToken);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        try
        {
            lock (_publicationGate)
            {
                if (!_session.IsCurrent(expected)) return;
                _loginCancellation = lifetime;
            }

            LastLoginErrorKey = null;
            if (!IsAccountConfigured())
            {
                throw new HandledException(
                    new InvalidOperationException("The build has no valid account endpoint or public OAuth client ID."),
                    new DynamicLocaleKey(LocaleKey.OAuthCloudClient_AccountNotConfigured));
            }

            var existing = await TryGetExistingSessionTokenAsync(lifetime.Token);
            if (existing is not null)
            {
                Publish(expected, () => LoginStatus = CloudClientLoginStatus.AutoLoggingIn);
                try
                {
                    await CompleteLoginAsync(expected, isRestoredSession: false, lifetime.Token);
                    return;
                }
                catch (Exception ex) when (IsRejectedSessionException(ex) && !_session.Snapshot.Connected)
                {
                    _logger.LogInformation(ex, "Stored OAuth session was rejected while loading user profile. Proceeding to interactive login.");
                }
            }

            if (SignedOutStatus == CloudClientLoginStatus.NotConfigured)
            {
                return;
            }

            if (App.Launcher is IUriSchemeHandler callback && !await callback.EnsureUriSchemeHandlerAsync(new Uri(RedirectUri)))
            {
                throw new HandledException(
                    new InvalidOperationException("The application URI callback could not be registered."),
                    new DynamicLocaleKey(LocaleKey.OAuthCloudClient_CallbackRegistrationFailed));
            }

            lifetime.Token.ThrowIfCancellationRequested();
            expected = _session.Snapshot.Lifetime;
            using var flow = new InteractiveOAuthFlow(lifetime.Token);
            lock (_publicationGate)
            {
                if (!_session.IsCurrent(expected)) return;
                _activeAuthFlow = flow;
                LastLoginErrorKey = null;
                LoginStatus = SignedOutStatus;
            }

            var authorizeUri = flow.BuildAuthorizeUri();
            _logger.LogDebug("Starting the interactive account login flow.");
            if (!await App.Launcher.LaunchUriAsync(authorizeUri))
            {
                throw new InvalidOperationException("The desktop could not open the authorization URL in its default browser.");
            }

            var code = await flow.WaitForCodeAsync();
            Publish(expected, () => LoginStatus = CloudClientLoginStatus.AutoLoggingIn);

            var token = await _session.ExchangeCodeAsync(code, flow.Attempt, lifetime.Token);
            if (await _session.ReplaceAsync(token, expected, lifetime.Token) is not { } committedLifetime) return;

            expected = committedLifetime;
            await CompleteLoginAsync(expected, isRestoredSession: false, lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.Token.IsCancellationRequested)
        {
            if (!_session.Snapshot.Connected)
            {
                Publish(expected, () => LoginStatus = SignedOutStatus);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to complete login flow.");
            Publish(
                expected,
                () =>
                {
                    LoginStatus = CloudClientLoginStatus.LoginFailed;
                    LastLoginErrorKey = FriendlyError(ex);
                });
        }
        finally
        {
            lock (_publicationGate)
            {
                _activeAuthFlow = null;
                _loginCancellation = null;
            }

            _loginLock.Release();
        }
    }

    private async Task<TokenCredentials?> TryGetExistingSessionTokenAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _session.GetValidAsync(cancellationToken);
        }
        catch (AuthenticationException ex) when (ex.Failure.Recovery == AuthenticationRecovery.SignIn ||
                                                 ex.Failure.ExchangeOutcome == TokenExchangeOutcome.Unknown)
        {
            _logger.LogInformation("Stored OAuth refresh token was rejected or expired. Clearing local session before interactive login.");
            return null;
        }
    }

    /// <inheritdoc />
    public async Task LogoutAsync(CancellationToken cancellationToken)
    {
        lock (_publicationGate)
        {
            _loginCancellation?.Cancel();
            _activeAuthFlow?.Cancel();
        }

        await _loginLock.WaitAsync(cancellationToken);
        try
        {
            long stopped;
            lock (_publicationGate)
            {
                _loginCancellation?.Cancel();
                _activeAuthFlow?.Cancel();
                stopped = _session.Stop();
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ResetUserData();
                LastLoginErrorKey = null;
                LoginStatus = SignedOutStatus;
            });

            var result = await _session.FinishSignOutAsync(stopped, cancellationToken);
            if (!result.LocalCleanupConfirmed || !result.RemoteRevocationConfirmed)
            {
                _logger.LogWarning(
                    "Cloud sign-out cleanup: {Local}; revocation: {Remote}",
                    result.LocalCleanupConfirmed,
                    result.RemoteRevocationConfirmed);
            }
        }
        finally
        {
            LoginStatus = SignedOutStatus;
            _loginLock.Release();
        }
    }

    private void HandleSessionChanged(object? sender, EventArgs args)
    {
        var snapshot = _session.Snapshot;
        if (snapshot.Connected ||
            snapshot.Failure is not { } failure ||
            (failure.Recovery != AuthenticationRecovery.SignIn && failure.ExchangeOutcome != TokenExchangeOutcome.Unknown))
        {
            return;
        }

        Dispatcher.UIThread.PostOnDemand(() =>
        {
            lock (_publicationGate)
            {
                if (!_session.IsCurrent(snapshot.Lifetime) || _session.Snapshot.Connected || LoginStatus == SignedOutStatus)
                {
                    return;
                }

                ResetUserData();
                LoginStatus = CloudClientLoginStatus.LoginFailed;
                LastLoginErrorKey = FriendlyError(new AuthenticationException(failure));
            }
        });
    }

    private void Publish(long lifetime, Action publish)
    {
        lock (_publicationGate)
        {
            if (_session.IsCurrent(lifetime))
            {
                publish();
            }
        }
    }

    private void UpdateNotifications()
    {
        if (Subscription is not { } subscription)
        {
            _notificationManager.Clear();
            return;
        }

        if (subscription.Plan == SubscriptionPlan.Banned)
        {
            DynamicNotificationDescriptor[] notifications =
            [
                new(
                    "banned",
                    new DynamicLocaleKey(LocaleKey.OAuthCloudClient_BannedNotification_Title),
                    NotificationType.Error,
                    false)
            ];
            _notificationManager.Reset(notifications);
            return;
        }

        _notificationManager.Reset(GenerateNotifications());

        IEnumerable<DynamicNotificationDescriptor> GenerateNotifications()
        {
            if (subscription.Status == SubscriptionStatus.Unpaid)
            {
                yield return new DynamicNotificationDescriptor(
                    "unpaid",
                    new DynamicLocaleKey(LocaleKey.OAuthCloudClient_UnpaidNotification_Title),
                    NotificationType.Error,
                    false);
            }

            if (subscription.Plan != SubscriptionPlan.Free)
            {
                if (subscription.PeriodEnd is { } periodEnd && (periodEnd - DateTimeOffset.UtcNow).TotalDays > 7)
                {
                    if (subscription is { BonusCredits: < 10000, RemainingPlanCreditsRatio: > 0.01d and < 0.2d })
                    {
                        yield return new DynamicNotificationDescriptor(
                            "credits_running_low",
                            new DynamicLocaleKey(LocaleKey.OAuthCloudClient_CreditsRunningLowNotification_Content),
                            NotificationType.Warning);
                    }

                    if (subscription.RemainingFreeWebSearchRatio is > 0.01d and < 0.2d)
                    {
                        yield return new DynamicNotificationDescriptor(
                            "free_web_search_running_low",
                            new DynamicLocaleKey(LocaleKey.OAuthCloudClient_FreeWebSearchRunningLowNotification_Content),
                            NotificationType.Warning);
                    }
                }

                if (subscription.RemainingFreeWebSearchRatio <= 0d)
                {
                    yield return new DynamicNotificationDescriptor(
                        "free_web_search_depleted",
                        new DynamicLocaleKey(LocaleKey.OAuthCloudClient_FreeWebSearchDepletedNotification_Content),
                        NotificationType.Error);
                }
            }
        }
    }

    /// <inheritdoc />
    public DelegatingHandler CreateAuthenticationHandler() => new CloudAuthenticationHandler(_session);

    /// <inheritdoc />
    public string Host => "callback";

    /// <inheritdoc />
    public Task<bool> HandleAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        lock (_publicationGate)
        {
            if (_activeAuthFlow is null)
            {
                return Task.FromResult(false);
            }

            _activeAuthFlow.HandleCallback(uri.AbsoluteUri);
            return Task.FromResult(true);
        }
    }

    #region IAsyncInitializer

    /// <inheritdoc />
    static AsyncInitializerIndex IAsyncInitializer.Index => AsyncInitializerIndex.Network + 1;

    /// <summary>
    /// Starts silent restoration without blocking application startup.
    /// </summary>
    Task IAsyncInitializer.InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (SignedOutStatus == CloudClientLoginStatus.NotConfigured) return Task.CompletedTask;

        lock (_initializeTaskGate)
        {
            if (_initializeTask is null)
            {
                _initializeTask = InitializeCoreAsync(cancellationToken);
                _initializeTask.Detach(_logger.ToExceptionHandler());
            }
        }

        return Task.CompletedTask;
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        if (!await _loginLock.WaitAsync(0, linked.Token)) return;

        var expected = _session.Snapshot.Lifetime;
        try
        {
            LoginStatus = CloudClientLoginStatus.AutoLoggingIn;
            LastLoginErrorKey = null;

            await _session.RestoreAsync(expected, linked.Token);
            if (!_session.IsCurrent(expected)) return;

            if (_session.Snapshot.Connected)
            {
                var token = await TryGetExistingSessionTokenAsync(linked.Token);
                if (token is not null)
                {
                    try
                    {
                        await CompleteLoginAsync(expected, isRestoredSession: true, linked.Token);
                    }
                    catch (Exception ex) when (IsRejectedSessionException(ex) && !_session.Snapshot.Connected)
                    {
                        _logger.LogInformation(ex, "Stored OAuth session was rejected during silent login. Local session cleared.");
                        Publish(
                            expected,
                            () =>
                            {
                                LoginStatus = SignedOutStatus;
                                LastLoginErrorKey = null;
                            });
                    }

                    return;
                }
            }

            Publish(
                expected,
                () =>
                {
                    LoginStatus = SignedOutStatus;
                    LastLoginErrorKey = null;
                });
        }
        catch (OperationCanceledException) when (linked.Token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Silent login failed during initialization.");
            Publish(
                expected,
                () =>
                {
                    if (LoginStatus != CloudClientLoginStatus.LoginFailed)
                    {
                        LoginStatus = CloudClientLoginStatus.LoginFailed;
                        LastLoginErrorKey = FriendlyError(ex);
                    }
                });
        }
        finally
        {
            _loginLock.Release();
        }
    }

    #endregion

    private static bool IsRejectedSessionException(Exception ex) =>
        ex is OAuthTokenRequestException or AuthenticationException;

    private static IDynamicLocaleKey FriendlyError(Exception error)
    {
        if (error is not AuthenticationException auth)
        {
            return HandledSystemException.Handle(error).GetFriendlyMessage();
        }

        var key = auth.Failure.ExchangeOutcome == TokenExchangeOutcome.Unknown
            ? LocaleKey.OAuthCloudClient_TokenRejected
            : auth.Failure.Recovery switch
            {
                AuthenticationRecovery.SignIn => LocaleKey.OAuthCloudClient_TokenInvalidGrant,
                AuthenticationRecovery.Configuration => LocaleKey.OAuthCloudClient_TokenInvalidClient,
                AuthenticationRecovery.RetryLater => LocaleKey.OAuthCloudClient_TokenEndpointUnavailable,
                _ => LocaleKey.OAuthCloudClient_TokenRejected
            };
        return new FormattedDynamicLocaleKey(key, new DirectLocaleKey(auth.Failure.Code), new DirectLocaleKey(string.Empty));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _shutdown.Cancel();
        Volatile.Read(ref _subscriptionCancellation)?.Cancel();
        lock (_publicationGate)
        {
            _loginCancellation?.Cancel();
            _activeAuthFlow?.Cancel();
        }

        _session.Changed -= HandleSessionChanged;
        _session.Dispose();
    }

    private sealed partial record OAuthErrorResponse(
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("error_description")] string? ErrorDescription = null,
        [property: JsonPropertyName("error_uri")] string? ErrorUri = null
    )
    {
        [JsonSerializable(typeof(OAuthErrorResponse))]
        public partial class OAuthErrorResponseJsonSerializerContext : JsonSerializerContext;

        public static OAuthErrorResponse? FromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;

            try
            {
                return JsonSerializer.Deserialize(json, OAuthErrorResponseJsonSerializerContext.Default.OAuthErrorResponse);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    private sealed class OAuthTokenRequestException : HandledException
    {
        public string Error { get; }

        private OAuthTokenRequestException(
            HttpStatusCode statusCode,
            string error,
            string errorDescription,
            string? errorUri
        ) : base(
            new HttpRequestException(
                FormatExceptionMessage(statusCode, error, errorDescription, errorUri),
                null,
                statusCode),
            CreateFriendlyMessageKey(statusCode, error, errorDescription, errorUri),
            showDetails: false)
        {
            Error = error;
        }

        public static OAuthTokenRequestException FromResponse(HttpStatusCode statusCode, string responseContent)
        {
            var errorResponse = OAuthErrorResponse.FromJson(responseContent);
            var error = Normalize(errorResponse?.Error) ?? $"http_{(int)statusCode}";
            var errorDescription =
                Normalize(errorResponse?.ErrorDescription) ??
                Normalize(responseContent)?.ReplaceLineEndings(" ") ??
                statusCode.ToString();
            var errorUri = Normalize(errorResponse?.ErrorUri);

            return new OAuthTokenRequestException(statusCode, error, errorDescription, errorUri);
        }

        private static IDynamicLocaleKey CreateFriendlyMessageKey(
            HttpStatusCode statusCode,
            string error,
            string errorDescription,
            string? errorUri
        )
        {
            var key = error switch
            {
                "invalid_grant" or "invalid_token" => LocaleKey.OAuthCloudClient_TokenInvalidGrant,
                "invalid_client" => LocaleKey.OAuthCloudClient_TokenInvalidClient,
                "server_error" or "temporarily_unavailable" => LocaleKey.OAuthCloudClient_TokenEndpointUnavailable,
                _ when (int)statusCode >= 500 => LocaleKey.OAuthCloudClient_TokenEndpointUnavailable,
                _ => LocaleKey.OAuthCloudClient_TokenRejected
            };

            return new FormattedDynamicLocaleKey(
                key,
                new DirectLocaleKey(error),
                new DirectLocaleKey(string.IsNullOrWhiteSpace(errorUri) ? errorDescription : $"{errorDescription} ({errorUri})"));
        }

        private static string FormatExceptionMessage(
            HttpStatusCode statusCode,
            string error,
            string errorDescription,
            string? errorUri
        )
        {
            var message = $"OAuth token request failed with {(int)statusCode} {statusCode}: {error}. {errorDescription}";
            return string.IsNullOrWhiteSpace(errorUri) ? message : $"{message} {errorUri}";
        }

        private static string? Normalize(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            value = value.Trim();
            return value.Length <= 500 ? value : value[..500];
        }
    }

    private sealed class InteractiveOAuthFlow : IDisposable
    {
        public AuthorizationAttempt Attempt { get; } = new(new Uri(RedirectUri));
        private readonly TaskCompletionSource<string> _code = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _timeout;
        private readonly CancellationTokenRegistration _registration;

        public InteractiveOAuthFlow(CancellationToken cancellationToken)
        {
            _timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _timeout.CancelAfter(TimeSpan.FromMinutes(30));
            _registration = _timeout.Token.Register(() => _code.TrySetCanceled(_timeout.Token));
        }

        public Uri BuildAuthorizeUri() => new(
            AuthorizeEndpoint + "?" + string.Join(
                "&",
                new Dictionary<string, string>
                {
                    ["response_type"] = "code",
                    ["client_id"] = CloudConstants.ClientId,
                    ["redirect_uri"] = RedirectUri,
                    ["state"] = Attempt.State,
                    ["scope"] = Scopes,
                    ["code_challenge"] = Attempt.Challenge,
                    ["code_challenge_method"] = "S256"
                }.Select(static pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value))));

        public void HandleCallback(string value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !Attempt.TryAccept(uri, out var parameters)) return;
            if (parameters.TryGetValue("error", out var error) && !string.IsNullOrEmpty(error))
            {
                parameters.TryGetValue("error_description", out var description);
                _code.TrySetException(
                    new HandledSystemException(
                        new InvalidDataException($"OAuth Error: {error} - {description}"),
                        HandledSystemExceptionType.InvalidData,
                        new FormattedDynamicLocaleKey(
                            LocaleKey.OAuthCloudClient_OAuthError,
                            new DirectLocaleKey(error),
                            new DirectLocaleKey(description ?? string.Empty))));
                return;
            }

            if (!parameters.TryGetValue("code", out var code) || string.IsNullOrEmpty(code))
            {
                _code.TrySetException(
                    new HandledSystemException(
                        new InvalidDataException("No code found in callback."),
                        HandledSystemExceptionType.InvalidData,
                        new DynamicLocaleKey(LocaleKey.OAuthCloudClient_MissingCode)));
                return;
            }

            _code.TrySetResult(code);
        }

        public Task<string> WaitForCodeAsync() => _code.Task;
        public void Cancel() => _timeout.Cancel();

        public void Dispose()
        {
            _registration.Dispose();
            _timeout.Dispose();
        }
    }

    private sealed class CloudAuthenticationHandler(AuthenticationSession session)
        : AuthenticationHttpHandler(session, allowBodyReplay: false)
    {
        protected override void ValidateDestination(Uri? uri)
        {
            if (uri is null) throw new UserNotLoginException();

            if (!uri.IsAbsoluteUri)
            {
                // Named test clients may pass relative URIs against a test BaseAddress.
                return;
            }

            if (uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            {
                throw new UserNotLoginException();
            }

            var isTrusted = ((ReadOnlySpan<string>)[CloudConstants.AccountBaseUrl, CloudConstants.AIGatewayBaseUrl, CloudConstants.CloudBaseUrl])
                .AsValueEnumerable()
                .Any(value =>
                    Uri.TryCreate(value, UriKind.Absolute, out var destination) &&
                    destination.Scheme == uri.Scheme &&
                    destination.Authority == uri.Authority);

            if (!isTrusted)
            {
                throw new InvalidOperationException("Cloud credentials require a configured Cloud destination.");
            }
        }

        protected override void ApplyCredentials(HttpRequestMessage request, CredentialLease lease)
        {
            if (string.IsNullOrEmpty(lease.IdToken))
            {
                throw new UserNotLoginException();
            }

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", lease.IdToken);
            request.Headers.Remove("ew-device-id");
            request.Headers.Add("ew-device-id", RuntimeConstants.DeviceId);
        }

        protected override Exception CreateMissingSessionException() => new UserNotLoginException();
    }
}
