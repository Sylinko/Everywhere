using System.Net;
using System.Net.Http.Headers;
using Avalonia.Threading;
using Everywhere.Authentication;
using Everywhere.Common;
using Everywhere.Extensions;
using Microsoft.Extensions.Logging;

namespace Everywhere.Cloud;

partial class OAuthCloudClient
{
    // Request ownership and publication are UI-thread-affine. Subscription waits do not hold
    // the login gate; replacing this source invalidates even a late, uncancellable reply.
    private CancellationTokenSource? _subscriptionCancellation;
    private Task _subscriptionTask = Task.CompletedTask;

    private async Task CompleteLoginAsync(long expectedLifetime, bool isRestoredSession, CancellationToken cancellationToken)
    {
        var profile = await ReadUserProfileAsync(expectedLifetime, cancellationToken);
        if (profile.Subject is not { Length: > 0 } accountId)
        {
            throw new InvalidDataException("The userinfo response did not contain an account subject.");
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_session.IsCurrent(expectedLifetime)) return;

            ResetUserData();
            UserProfile = profile;
            // Publish startup ownership before LoggedIn allows sync to adopt the legacy account preference.
            RestoredAccountId = isRestoredSession ? accountId : null;
            LastLoginErrorKey = null;
            StartSubscriptionRefresh(cancellationToken).Detach(_logger.ToExceptionHandler());
            LoginStatus = CloudClientLoginStatus.LoggedIn;
        });
    }

    private async Task<UserProfile> ReadUserProfileAsync(long expectedLifetime, CancellationToken cancellationToken)
    {
        var lease = await _session.AcquireLeaseAsync(expectedLifetime, cancellationToken)
            ?? throw new UserNotLoginException("Cannot refresh user profile without an access token.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.CancellationToken);
        using var http = _httpClientFactory.CreateClient(TransportName);
        var response = await SendUserInfoRequestAsync(http, lease.AccessToken, linked.Token);
        try
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                var firstBody = await response.Content.ReadAsStringAsync(linked.Token);
                var firstError = OAuthTokenRequestException.FromResponse(response.StatusCode, firstBody);
                LogReceived401FromUserinfo(firstError.Error);

                response.Dispose();
                response = null;

                if (await _session.RefreshAsync(lease.Revision, cancellationToken) is null)
                {
                    throw firstError;
                }

                var renewedLease = await _session.AcquireLeaseAsync(expectedLifetime, cancellationToken)
                    ?? throw firstError;

                response = await SendUserInfoRequestAsync(http, renewedLease.AccessToken, linked.Token);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    var retryBody = await response.Content.ReadAsStringAsync(linked.Token);
                    var retryError = OAuthTokenRequestException.FromResponse(response.StatusCode, retryBody);
                    LogRefreshedAccessTokenWasStillRejectedByUserinfoWith401(retryError);

                    await _session.ClearLocalCredentialsAsync(
                        expectedLifetime,
                        renewedLease.Revision,
                        new AuthenticationFailure(AuthenticationRecovery.SignIn, retryError.Error, HttpStatusCode.Unauthorized),
                        CancellationToken.None);
                    throw retryError;
                }
            }

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync(UserProfileJsonSerializerContext.Default.UserProfile, linked.Token)
                ?? throw new InvalidDataException("The userinfo response did not contain a profile.");
        }
        finally
        {
            response?.Dispose();
        }
    }

    private static async Task<HttpResponseMessage> SendUserInfoRequestAsync(
        HttpClient http,
        string accessToken,
        CancellationToken cancellationToken
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, UserInfoEndpoint);
        // Better Auth userinfo requires the opaque access token, not the ID token used by service APIs.
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await http.SendAsync(request, cancellationToken);
    }

    async Task ICloudClient.ReloadUserDataAsync(CancellationToken cancellationToken)
    {
        if (!await _userDataLock.WaitAsync(0, cancellationToken))
        {
            return;
        }

        try
        {
            // Opening the flyout during initial subscription loading joins that request.
            // Cancelling the flyout's wait does not cancel the login-owned refresh.
            Task? pending = null;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                pending = IsSubscriptionLoading ? _subscriptionTask : null;
            });
            if (pending is not null)
            {
                await pending.WaitAsync(cancellationToken);
                return;
            }

            var previous = UserProfile;
            if (previous is null || LoginStatus != CloudClientLoginStatus.LoggedIn)
            {
                return;
            }

            var expectedLifetime = _session.Snapshot.Lifetime;
            var profile = await ReadUserProfileAsync(expectedLifetime, cancellationToken);
            var refresh = Task.CompletedTask;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (cancellationToken.IsCancellationRequested ||
                    !_session.IsCurrent(expectedLifetime) ||
                    !ReferenceEquals(UserProfile, previous) ||
                    profile.Subject is not { } accountId ||
                    accountId != previous.Subject)
                {
                    return;
                }

                UserProfile = profile;
                refresh = StartSubscriptionRefresh(cancellationToken);
            });
            await refresh;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            _logger.LogWarning(error, "Failed to refresh user profile.");
        }
        finally
        {
            _userDataLock.Release();
        }
    }

    private Task StartSubscriptionRefresh(CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _subscriptionCancellation = source;
        OnPropertyChanged(nameof(IsSubscriptionLoading));
        _subscriptionTask = ReadSubscriptionAsync(source);
        return _subscriptionTask;
    }

    private async Task ReadSubscriptionAsync(CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            using var http = _httpClientFactory.CreateClient(nameof(ICloudClient));
            using var response = await http.GetAsync(SubscriptionEndpoint, token);
            var payload = await ApiPayload<SubscriptionInformation>.EnsureSuccessFromHttpResponseJsonAsync(
                response,
                SubscriptionInformationJsonSerializerContext.Default.ApiPayloadSubscriptionInformation.Options,
                token);
            var subscription = payload.EnsureData();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ReferenceEquals(_subscriptionCancellation, source) && !token.IsCancellationRequested)
                {
                    Subscription = subscription;
                    SubscriptionErrorKey = null;
                    UpdateNotifications();
                }
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            _logger.LogWarning(error, "Failed to refresh subscription.");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ReferenceEquals(_subscriptionCancellation, source) && !token.IsCancellationRequested)
                {
                    SubscriptionErrorKey = HandledSystemException.Handle(error).GetFriendlyMessage();
                }
            });
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ReferenceEquals(_subscriptionCancellation, source))
                {
                    _subscriptionCancellation = null;
                    OnPropertyChanged(nameof(IsSubscriptionLoading));
                }
            });
            source.Dispose();
        }
    }

    private void ResetUserData()
    {
        var previous = _subscriptionCancellation;
        _subscriptionCancellation = null;
        // Invalidate publication before cancellation. The request's finally owns disposal.
        previous?.Cancel();
        OnPropertyChanged(nameof(IsSubscriptionLoading));
        UserProfile = null;
        RestoredAccountId = null;
        Subscription = null;
        SubscriptionErrorKey = null;
        UpdateNotifications();
    }

    [LoggerMessage(LogLevel.Debug, "Received 401 from userinfo (error: {OAuthError}). Attempting to force refresh token.")]
    partial void LogReceived401FromUserinfo(string oAuthError);

    [LoggerMessage(LogLevel.Warning, "Refreshed access token was still rejected by userinfo with 401. Clearing local session.")]
    partial void LogRefreshedAccessTokenWasStillRejectedByUserinfoWith401(OAuthTokenRequestException oAuthTokenRequestException);
}
