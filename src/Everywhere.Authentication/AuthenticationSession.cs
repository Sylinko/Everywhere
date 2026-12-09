using System.Text.Json.Serialization;

namespace Everywhere.Authentication;

/// <summary>
/// Owns a single credential set.
///
/// A refresh is shared and bounded independently of waiter cancellation.
/// Stop invalidates requests immediately, but drains dispatched renewal
/// so sign-out can revoke its replacement token.
/// </summary>
public abstract partial class AuthenticationSession : IDisposable
{
    /// <summary>
    /// Gets the session disposal token for provider work that has its own timeout.
    /// </summary>
    protected CancellationToken ShutdownToken => _shutdownToken;

    /// <summary>
    /// Gets an atomic, credential-free view of the current lifetime, revision, and recovery state.
    /// </summary>
    public SessionSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return new SessionSnapshot(_lifetime, _credentials?.Revision, _credentials is not null, _persistence, _failure);
            }
        }
    }

    /// <summary>
    /// Signals state changes on the thread completing the operation; UI consumers must marshal delivery.
    /// </summary>
    public event EventHandler? Changed;

    private readonly ICredentialPersistence _store;
    private readonly TimeSpan _margin;

    // _gate protects memory; _operations serializes transactions before taking the cross-process storage lease.
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _shutdownToken;
    private readonly List<CancellationTokenSource> _oldLifetimes = [];

    private CancellationTokenSource _requests = new();
    private TokenCredentials? _credentials;
    private TokenCredentials? _retired;
    private Task<TokenCredentials?>? _renewal;
    private long _lifetime;
    private bool _disposed;
    private CredentialPersistence _persistence;
    private AuthenticationFailure? _failure;

    /// <summary>
    /// Creates a session for one provider credential slot. Transports remain owned by the caller.
    /// </summary>
    /// <param name="store">The caller-owned persistence adapter used for complete credential transactions.</param>
    /// <param name="expiryMargin">The lead time before expiry at which credential access triggers renewal.</param>
    protected AuthenticationSession(ICredentialPersistence store, TimeSpan expiryMargin)
    {
        _store = store;
        _margin = expiryMargin;
        _shutdownToken = _shutdown.Token;
    }

    /// <summary>
    /// Gets whether refresh tokens rotate on use so an uncertain network error after dispatch must
    /// prevent reuse of the previous refresh token. Providers with non-rotating refresh tokens can
    /// override this to <see langword="false"/> to preserve stored credentials across transient errors.
    /// </summary>
    protected virtual bool UsesRotatingRefreshTokens => true;

    /// <summary>
    /// Exchanges a refresh token once and validates the returned credentials. Failures must distinguish
    /// confirmed rejection from an uncertain exchange; unclassified failures are treated as uncertain.
    /// The supplied token belongs to the shared renewal, never an individual waiter.
    /// </summary>
    protected abstract Task<TokenCredentials> RefreshCoreAsync(TokenCredentials credentials, CancellationToken cancellationToken);

    /// <summary>
    /// Attempts provider-specific revocation and reports confirmation independently of local cleanup.
    /// The supplied token cancels remote work only; the session still deletes local credentials.
    /// </summary>
    protected abstract Task<bool> RevokeCoreAsync(TokenCredentials credentials, CancellationToken cancellationToken);

    /// <summary>
    /// Checks the lifetime fence and disposal state, without asserting connectivity or token freshness.
    /// </summary>
    public bool IsCurrent(long lifetime)
    {
        lock (_gate) return !_disposed && lifetime == _lifetime;
    }

    /// <summary>
    /// Sensitive provider infrastructure only; metadata can contain authorization nonce history.
    /// Public provider snapshots must project just verified identity and granted capabilities.
    /// </summary>
    public string? ReadProtectedMetadata()
    {
        lock (_gate) return _credentials?.Metadata;
    }

    /// <summary>
    /// Loads protected credentials if the captured lifetime still matches, without contacting the provider.
    /// A pending renewal marker leaves the session disconnected because its remote outcome is unknown.
    /// </summary>
    /// <param name="expectedLifetime">The lifetime captured before startup restoration began.</param>
    /// <param name="cancellationToken">Cancels waiting for storage and reading the saved state.</param>
    public async Task RestoreAsync(long expectedLifetime, CancellationToken cancellationToken = default)
    {
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var ownership = await _store.AcquireAsync(cancellationToken).ConfigureAwait(false);
            if (!IsCurrent(expectedLifetime)) return;

            var saved = await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (!IsCurrent(expectedLifetime)) return;

                if (saved?.RenewalPending == true)
                {
                    _failure = new AuthenticationFailure(
                        AuthenticationRecovery.SignIn,
                        "renewal_outcome_unknown",
                        ExchangeOutcome: TokenExchangeOutcome.Unknown);
                    _retired = saved;
                    _credentials = null;
                }
                else
                {
                    _credentials = saved;
                    _failure = null;
                }

                _persistence = CredentialPersistence.Durable;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (AuthenticationException ex)
        {
            SetFailure(expectedLifetime, ex.Failure);
            Changed?.Invoke(this, EventArgs.Empty);
            throw;
        }
        catch
        {
            var failure = new AuthenticationFailure(AuthenticationRecovery.Storage, "credential_read_failed");
            SetFailure(expectedLifetime, failure);
            Changed?.Invoke(this, EventArgs.Empty);
            throw new AuthenticationException(failure);
        }
        finally
        {
            _operations.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Activates an authorized credential set and advances the lifetime, canceling previous request leases.
    /// Persistence failure can still activate memory-only credentials and is recorded in the snapshot.
    /// </summary>
    /// <param name="credentials">The provider-validated replacement credential set.</param>
    /// <param name="expectedLifetime">The lifetime captured before interactive authorization began.</param>
    /// <param name="cancellationToken">Cancels ownership acquisition; persistence already in progress runs to completion.</param>
    /// <returns>The committed lifetime, or null if it changed; a late persisted result is retained for sign-out cleanup.</returns>
    public async Task<long?> ReplaceAsync(TokenCredentials credentials, long expectedLifetime, CancellationToken cancellationToken)
    {
        long committedLifetime;
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var ownership = await _store.AcquireAsync(cancellationToken).ConfigureAwait(false);
            if (!IsCurrent(expectedLifetime)) return null;

            var persistence = await PersistAsync(credentials).ConfigureAwait(false);
            lock (_gate)
            {
                if (!IsCurrent(expectedLifetime))
                {
                    _retired = credentials;
                    _persistence = persistence;
                    return null;
                }

                AdvanceLifetime();
                committedLifetime = _lifetime;
                _credentials = credentials;
                _retired = null;
                _persistence = persistence;
                _failure = PersistenceFailure(persistence);
            }
        }
        finally
        {
            _operations.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return committedLifetime;
    }

    /// <summary>
    /// Returns credentials, renewing within the expiry margin, or null when disconnected.
    /// The result is a secret snapshot, not request authority; dispatchers must acquire a lease instead.
    /// </summary>
    /// <param name="cancellationToken">Cancels this wait without canceling a shared renewal.</param>
    public async Task<TokenCredentials?> GetValidAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_credentials is null) return null;
            if (_credentials.IsFresh(_margin)) return _credentials;
        }

        return await RefreshAsync(null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A failed revision allows a safe provider recovery path to reuse an already rotated credential without
    /// refreshing it again. This method does not replay HTTP requests.
    /// </summary>
    /// <param name="failedRevision">The rejected revision, or null to request renewal unconditionally.</param>
    /// <param name="cancellationToken">Cancels this wait; shared renewal has its own timeout and shutdown token.</param>
    /// <returns>The renewed or already-rotated credentials, or null if the session is no longer current.</returns>
    public Task<TokenCredentials?> RefreshAsync(Guid? failedRevision, CancellationToken cancellationToken)
    {
        Task<TokenCredentials?> work;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_credentials is null)
            {
                return Task.FromResult<TokenCredentials?>(null);
            }

            if (failedRevision is { } failed && _credentials.Revision != failed && _credentials.IsFresh(_margin))
            {
                return Task.FromResult<TokenCredentials?>(_credentials);
            }

            if (_renewal is null || _renewal.IsCompleted)
            {
                _renewal = RenewAsync(_lifetime, _credentials.Revision);
            }

            work = _renewal;
        }

        return work.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Refreshes if needed and leases the current credential under the lifetime fence.
    /// </summary>
    /// <param name="expectedLifetime">The sign-in lifetime to which the requesting client is bound.</param>
    /// <param name="cancellationToken">Cancels waiting for a shared renewal.</param>
    /// <returns>A lease for the current revision, or null when the same lifetime has no credentials.</returns>
    public async Task<CredentialLease?> AcquireLeaseAsync(long expectedLifetime, CancellationToken cancellationToken = default)
    {
        if (!IsCurrent(expectedLifetime))
        {
            throw new AuthenticationException(new AuthenticationFailure(AuthenticationRecovery.SignIn, "session_changed"));
        }

        await GetValidAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            if (!IsCurrent(expectedLifetime))
            {
                throw new AuthenticationException(new AuthenticationFailure(AuthenticationRecovery.SignIn, "session_changed"));
            }

            if (_credentials is null) return null;

            if (!_credentials.IsFresh(TimeSpan.Zero))
            {
                throw new AuthenticationException(new AuthenticationFailure(AuthenticationRecovery.SignIn, "session_changed"));
            }

            return new CredentialLease(this, _credentials, expectedLifetime, _requests.Token);
        }
    }

    /// <summary>
    /// Stops local requests synchronously.
    /// </summary>
    /// <param name="failure">An optional failure to retain in the disconnected snapshot.</param>
    /// <returns>The new lifetime to pass to <see cref="FinishSignOutAsync"/>.</returns>
    /// <remarks>
    /// Cancels existing leases but leaves dispatched renewal running so cleanup can revoke its result.
    /// Local storage and remote credentials are not removed until sign-out cleanup is requested.
    /// </remarks>
    public long Stop(AuthenticationFailure? failure = null)
    {
        long lifetime;
        lock (_gate)
        {
            if (_disposed) return _lifetime;

            _retired = _credentials ?? _retired;
            _credentials = null;
            if (failure is not null) _failure = failure;
            AdvanceLifetime();
            lifetime = _lifetime;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return lifetime;
    }

    /// <summary>
    /// Drains credential transactions, attempts revocation, and deletes local credentials for a stopped lifetime.
    /// </summary>
    /// <param name="stoppedLifetime">The lifetime returned by <see cref="Stop"/>.</param>
    /// <param name="cancellationToken">Cancels remote revocation only; local ownership acquisition and deletion still run.</param>
    /// <returns>Independent local and remote cleanup results; a newer lifetime prevents cleanup.</returns>
    public async Task<SignOutResult> FinishSignOutAsync(long stoppedLifetime, CancellationToken cancellationToken)
    {
        // A dispatched rotation owns _operations and a maximum 30-second network lifetime.
        await _operations.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        var result = new SignOutResult(false, false, null);
        try
        {
            await using var ownership = await _store.AcquireAsync(CancellationToken.None).ConfigureAwait(false);
            if (!IsCurrent(stoppedLifetime))
            {
                return new SignOutResult(false, false, new AuthenticationFailure(AuthenticationRecovery.SignIn, "session_changed"));
            }

            result = await RevokeAndDeleteCredentialsAsync(cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                _retired = null;
                _failure = result.Failure;
                _persistence = result.LocalCleanupConfirmed ? CredentialPersistence.Durable : CredentialPersistence.CleanupIncomplete;
            }
        }
        catch
        {
            var failure = new AuthenticationFailure(AuthenticationRecovery.Storage, "credential_cleanup_failed");
            result = result with { Failure = failure };
            lock (_gate)
            {
                if (IsCurrent(stoppedLifetime))
                {
                    _failure = failure;
                    _persistence = CredentialPersistence.CleanupIncomplete;
                }
            }
        }
        finally
        {
            _operations.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    /// <summary>
    /// Clears local credentials and advances the lifetime without attempting remote revocation.
    /// Used when an upstream resource endpoint explicitly rejects a refreshed credential.
    /// </summary>
    public async Task<bool> ClearLocalCredentialsAsync(
        long expectedLifetime,
        Guid? expectedRevision = null,
        AuthenticationFailure? failure = null,
        CancellationToken cancellationToken = default
    )
    {
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var ownership = await _store.AcquireAsync(cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (!IsCurrent(expectedLifetime)) return false;
                if (expectedRevision is { } rev && _credentials?.Revision != rev) return false;

                _retired = null;
                _credentials = null;
                if (failure is not null) _failure = failure;
                AdvanceLifetime();
            }

            try
            {
                await _store.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
                lock (_gate) _persistence = CredentialPersistence.Durable;
            }
            catch
            {
                lock (_gate)
                {
                    _persistence = CredentialPersistence.CleanupIncomplete;
                    _failure ??= new AuthenticationFailure(AuthenticationRecovery.Storage, "credential_delete_failed");
                }
            }
        }
        finally
        {
            _operations.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <inheritdoc />
    /// <remarks>Cancels renewal and request leases without deleting stored credentials or revoking the account.</remarks>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _credentials = null;
            _retired = null;
            _shutdown.Cancel();
            _requests.Cancel();

            // Tokens are still observed by outstanding leases. Sources live until session shutdown.
            _requests.Dispose();
            foreach (var lifetime in _oldLifetimes)
            {
                lifetime.Dispose();
            }

            _shutdown.Dispose();
        }
    }

    private async Task<SignOutResult> RevokeAndDeleteCredentialsAsync(CancellationToken cancellationToken)
    {
        // The caller holds _operations and the storage lease throughout revocation and deletion.
        TokenCredentials? credentials;
        lock (_gate) credentials = _retired;

        AuthenticationFailure? failure = null;
        try
        {
            credentials = await _store.ReadAsync(CancellationToken.None).ConfigureAwait(false) ?? credentials;
        }
        catch
        {
            failure = new AuthenticationFailure(AuthenticationRecovery.Storage, "credential_read_failed");
        }

        // A late refresh saved privately is newer than the persisted pending marker.
        lock (_gate)
        {
            if (_retired is { RenewalPending: false } latest &&
                (credentials is null ||
                    _persistence != CredentialPersistence.Durable ||
                    credentials.RenewalPending && credentials.Revision != latest.Revision))
            {
                credentials = latest;
            }
        }

        var isRemoteRevocationConfirmed = false;
        try
        {
            isRemoteRevocationConfirmed = credentials is null
                ? failure is null
                : await RevokeCoreAsync(credentials, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // A failed or canceled revocation must still proceed to local deletion below.
        }

        if (!isRemoteRevocationConfirmed)
        {
            failure ??= new AuthenticationFailure(AuthenticationRecovery.RetryLater, "revocation_unconfirmed");
        }

        var isLocalCleanupConfirmed = false;
        try
        {
            await _store.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
            isLocalCleanupConfirmed = true;
        }
        catch
        {
            failure = new AuthenticationFailure(AuthenticationRecovery.Storage, "credential_delete_failed");
        }

        return new SignOutResult(isLocalCleanupConfirmed, isRemoteRevocationConfirmed, failure);
    }

    private async Task<TokenCredentials?> RenewAsync(long expectedLifetime, Guid expectedRevision)
    {
        // Ensure task ownership is published before any synchronous provider/storage completion.
        await Task.Yield();
        try
        {
            await _operations.WaitAsync(_shutdownToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdownToken.IsCancellationRequested)
        {
            return null;
        }

        var isDispatched = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await using var ownership = await _store.AcquireAsync(timeout.Token).ConfigureAwait(false);
            if (!IsCurrent(expectedLifetime)) return null;

            TokenCredentials? credentials;
            lock (_gate) credentials = _credentials;
            if (credentials is null) return null;

            if (Snapshot.Persistence == CredentialPersistence.Durable)
            {
                var persisted = await _store.ReadAsync(timeout.Token).ConfigureAwait(false);
                if (persisted is null || persisted.RenewalPending)
                {
                    throw new AuthenticationException(new AuthenticationFailure(AuthenticationRecovery.SignIn, "renewable_session_unavailable"));
                }

                credentials = persisted;
                if (credentials.Revision != expectedRevision && credentials.IsFresh(_margin))
                {
                    lock (_gate)
                    {
                        if (IsCurrent(expectedLifetime)) _credentials = credentials;
                    }

                    return IsCurrent(expectedLifetime) ? credentials : null;
                }
            }

            if (string.IsNullOrEmpty(credentials.RefreshToken))
            {
                throw new AuthenticationException(new AuthenticationFailure(AuthenticationRecovery.SignIn, "refresh_token_missing"));
            }

            // A crash or ambiguous response after dispatch must never restore a rotating token.
            var isJournaled = UsesRotatingRefreshTokens && Snapshot.Persistence != CredentialPersistence.MemoryOnly;
            if (isJournaled)
            {
                await _store.WriteAsync(credentials.WithRenewalPending(true), timeout.Token).ConfigureAwait(false);
            }

            if (!IsCurrent(expectedLifetime)) return null;

            TokenCredentials? result;
            try
            {
                isDispatched = true;
                result = await RefreshCoreAsync(credentials, timeout.Token).ConfigureAwait(false);
            }
            catch (AuthenticationException ex) when (ex.Failure.ExchangeOutcome is TokenExchangeOutcome.NotDispatched or TokenExchangeOutcome.Rejected)
            {
                if (ex.Failure is { ExchangeOutcome: TokenExchangeOutcome.Rejected, Recovery: AuthenticationRecovery.SignIn })
                {
                    // The provider explicitly rejected the grant: remove dead credentials rather than leaving them pending.
                    try
                    {
                        await _store.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        lock (_gate)
                        {
                            if (IsCurrent(expectedLifetime))
                            {
                                _persistence = CredentialPersistence.CleanupIncomplete;
                            }
                        }
                    }
                }
                else if (isJournaled && ex.Failure.Recovery != AuthenticationRecovery.SignIn)
                {
                    await _store.WriteAsync(credentials.WithRenewalPending(false), CancellationToken.None).ConfigureAwait(false);
                }

                throw;
            }
            catch (AuthenticationException ex)
            {
                throw new AuthenticationException(ex.Failure with { ExchangeOutcome = TokenExchangeOutcome.Unknown });
            }
            catch
            {
                throw new AuthenticationException(
                    new AuthenticationFailure(
                        AuthenticationRecovery.RetryLater,
                        "renewal_outcome_unknown",
                        ExchangeOutcome: TokenExchangeOutcome.Unknown));
            }

            lock (_gate)
            {
                if (!IsCurrent(expectedLifetime))
                {
                    _retired = result;
                    return null;
                }
            }

            var persistence = await PersistAsync(result).ConfigureAwait(false);
            lock (_gate)
            {
                if (!IsCurrent(expectedLifetime))
                {
                    _retired = result;
                    _persistence = persistence;
                    return null;
                }

                _credentials = result;
                _persistence = persistence;
                _failure = PersistenceFailure(persistence);
            }

            return result;
        }
        catch (AuthenticationException ex)
        {
            SetFailure(expectedLifetime, ex.Failure);
            var isTerminal = ex.Failure.Recovery == AuthenticationRecovery.SignIn ||
                UsesRotatingRefreshTokens && ex.Failure.ExchangeOutcome == TokenExchangeOutcome.Unknown;
            if (!isTerminal)
            {
                throw;
            }

            lock (_gate)
            {
                if (IsCurrent(expectedLifetime))
                {
                    _retired = UsesRotatingRefreshTokens && isDispatched && ex.Failure.ExchangeOutcome == TokenExchangeOutcome.Unknown
                        ? _credentials?.WithRenewalPending(true)
                        : _credentials;
                    _credentials = null;
                    AdvanceLifetime();
                }
            }

            throw;
        }
        catch (OperationCanceledException) when (_shutdownToken.IsCancellationRequested)
        {
            return null;
        }
        catch
        {
            SetFailure(expectedLifetime, new AuthenticationFailure(AuthenticationRecovery.Storage, "credential_operation_failed"));
            throw new AuthenticationException(new AuthenticationFailure(AuthenticationRecovery.Storage, "credential_operation_failed"));
        }
        finally
        {
            _operations.Release();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task<CredentialPersistence> PersistAsync(TokenCredentials credentials)
    {
        try
        {
            await _store.WriteAsync(credentials, CancellationToken.None).ConfigureAwait(false);
            return CredentialPersistence.Durable;
        }
        catch
        {
            try
            {
                await _store.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
                return CredentialPersistence.MemoryOnly;
            }
            catch
            {
                return CredentialPersistence.CleanupIncomplete;
            }
        }
    }

    private void AdvanceLifetime()
    {
        _lifetime++;
        var previous = _requests;
        _requests = new CancellationTokenSource();
        _oldLifetimes.Add(previous);
        previous.Cancel();
    }

    private void SetFailure(long lifetime, AuthenticationFailure failure)
    {
        lock (_gate)
        {
            if (IsCurrent(lifetime))
            {
                _failure = failure;
            }
        }
    }

    private static AuthenticationFailure? PersistenceFailure(CredentialPersistence persistence) => persistence switch
    {
        CredentialPersistence.MemoryOnly => new AuthenticationFailure(AuthenticationRecovery.Storage, "durable_recovery_lost"),
        CredentialPersistence.CleanupIncomplete => new AuthenticationFailure(AuthenticationRecovery.Storage, "stale_credential_cleanup_failed"),
        _ => null
    };
}

/// <summary>
/// Sensitive request authority that must not be persisted or logged. Validate immediately before
/// dispatch and link the entire response lifetime to <see cref="CancellationToken"/>.
/// </summary>
public sealed class CredentialLease
{
    /// <summary>
    /// Gets the secret access token captured by this lease.
    /// </summary>
    [JsonIgnore]
    public string AccessToken => _credentials.AccessToken;

    /// <summary>
    /// Gets the captured identity token, used by Cloud resource requests when available.
    /// </summary>
    [JsonIgnore]
    public string? IdToken => _credentials.IdToken;

    /// <summary>
    /// Gets the cancellation token for sign-out, replacement, terminal renewal failure, or session disposal.
    /// </summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>
    /// Gets the sign-in lifetime that authorized this request.
    /// </summary>
    public long Lifetime { get; }

    /// <summary>
    /// Gets the captured token revision to identify a rejected credential during safe provider recovery.
    /// </summary>
    public Guid Revision => _credentials.Revision;

    private readonly AuthenticationSession _owner;
    private readonly TokenCredentials _credentials;

    internal CredentialLease(AuthenticationSession owner, TokenCredentials credentials, long lifetime, CancellationToken cancellationToken)
    {
        _owner = owner;
        _credentials = credentials;
        Lifetime = lifetime;
        CancellationToken = cancellationToken;
    }

    /// <summary>
    /// Returns protected provider metadata belonging to this lease's exact credential revision.
    /// </summary>
    public string? ReadProtectedMetadata() => _credentials.Metadata;

    /// <summary>
    /// Checks the captured lifetime and token expiry immediately before sending a request.
    /// Successful rotation alone does not invalidate leases already issued in the same lifetime.
    /// </summary>
    /// <exception cref="AuthenticationException">The session stopped, was replaced or disposed, or the token expired.</exception>
    public void Validate()
    {
        if (!_owner.IsCurrent(Lifetime) || CancellationToken.IsCancellationRequested || !_credentials.IsFresh(TimeSpan.Zero))
        {
            throw new AuthenticationException(new AuthenticationFailure(AuthenticationRecovery.SignIn, "session_changed"));
        }
    }
}
