using System.Diagnostics.CodeAnalysis;
using Everywhere.AI;
using Everywhere.Common;
using Everywhere.Harness;
using Everywhere.Modding.Abstractions;

namespace Everywhere.Authentication;

/// <summary>
/// Describes the current local readiness of an external authentication account.
/// </summary>
public enum AuthenticationAccountStatus
{
    /// <summary>
    /// Valid or refreshable credentials are available locally.
    /// </summary>
    Connected,

    /// <summary>
    /// The account must be reauthorized interactively before requests can succeed.
    /// </summary>
    SignInRequired,

    /// <summary>
    /// An operational or storage error prevents normal credential use.
    /// </summary>
    Error
}

/// <summary>
/// Credential-free presentation DTO describing an external account registered with an <see cref="IAuthenticationProvider"/>.
/// </summary>
/// <param name="Id">Stable provider-scoped account identifier persisted in <see cref="ExternalAuthentication.AccountId"/>.</param>
/// <param name="DisplayName">Primary human-readable label (for example, name or email).</param>
/// <param name="SecondaryLabel">Optional secondary metadata (for example, email, workspace, or plan).</param>
/// <param name="Status">Current local status of the account credentials.</param>
/// <param name="StatusMessageKey">Optional localized status hint.</param>
public sealed record AuthenticationAccountInfo(
    string Id,
    string DisplayName,
    string? SecondaryLabel = null,
    AuthenticationAccountStatus Status = AuthenticationAccountStatus.Connected,
    IDynamicLocaleKey? StatusMessageKey = null
);

/// <summary>
/// Host extension contract implemented by mods (or host extensions) that supply account-based authentication.
/// </summary>
public interface IAuthenticationProvider
{
    /// <summary>
    /// Gets the globally unique stable provider identifier (for example, <c>everywhere.openai-oauth</c>).
    /// </summary>
    string Id { get; }

    /// <summary>
    /// Gets the localized display name shown in authentication selectors and management UI.
    /// </summary>
    IDynamicLocaleKey DisplayNameKey { get; }

    /// <summary>
    /// Gets an optional localized description of this authentication provider.
    /// </summary>
    IDynamicLocaleKey? DescriptionKey { get; }

    /// <summary>
    /// Gets an optional icon rendered alongside this provider in UI.
    /// </summary>
    ColoredIcon? Icon { get; }

    /// <summary>
    /// Raised when the set of accounts or their status changes.
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Lists currently persisted accounts without exposing secret tokens.
    /// </summary>
    IReadOnlyList<AuthenticationAccountInfo> ListAccounts();

    /// <summary>
    /// Runs an interactive sign-in flow and returns the newly signed-in account, or <see langword="null"/> if cancelled.
    /// </summary>
    Task<AuthenticationAccountInfo?> SignInAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reauthorizes an existing account in place, preserving its <see cref="AuthenticationAccountInfo.Id"/>.
    /// </summary>
    Task<AuthenticationAccountInfo?> ReauthorizeAsync(string accountId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Signs out and removes local credentials for <paramref name="accountId"/>.
    /// </summary>
    Task SignOutAsync(string accountId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets whether custom user HTTP request headers configured on the assistant may be sent when this provider authenticates requests.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    bool SupportsCustomRequestHeaders => true;

    /// <summary>
    /// Gets whether sampling parameters such as <c>temperature</c> and <c>top_p</c> may be sent when this provider authenticates requests.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    bool SupportsSamplingParameters => true;

    /// <summary>
    /// Determines whether credentials issued by this provider may be sent to the specified <paramref name="schema"/> and <paramref name="endpoint"/>.
    /// </summary>
    bool SupportsEndpoint(ModelProviderSchema schema, string? endpoint);

    /// <summary>
    /// Wraps <paramref name="innerHandler"/> with a request handler that injects credentials for <paramref name="authentication"/>.
    /// </summary>
    HttpMessageHandler CreateHttpHandler(ExternalAuthentication authentication, HttpMessageHandler innerHandler);

    /// <summary>
    /// Optionally enriches exception evidence extracted from failed requests using this provider.
    /// </summary>
    void EnrichExceptionEvidence(ChatExceptionEvidence evidence) { }

    /// <summary>
    /// Optionally normalizes provider-specific authentication exceptions into <see cref="HandledChatException"/>.
    /// </summary>
    HandledChatException? NormalizeException(ChatExceptionEvidence evidence) => null;
}

/// <summary>
/// Represents one model entry reported by an account-scoped <see cref="IAccountModelCatalogProvider"/>.
/// Host catalog resolution joins <see cref="ModelId"/> against built-in <c>models.dev</c> metadata when available,
/// falling back to <see cref="FallbackTemplate"/> (or synthesized defaults) for provider-exclusive models.
/// </summary>
public sealed record AccountModelCatalogEntry(
    string ModelId,
    string? DisplayName = null,
    ModelDefinitionTemplate? FallbackTemplate = null
);

/// <summary>
/// Point-in-time snapshot of an account's dynamically discovered model catalog.
/// </summary>
public sealed record AccountModelCatalogState(
    IReadOnlyList<AccountModelCatalogEntry> Models,
    bool IsAuthoritative,
    bool IsSignInRequired,
    bool IsRefreshing = false
);

/// <summary>
/// Optional interface implemented by an <see cref="IAuthenticationProvider"/> whose signed-in accounts
/// expose account-specific model visibility fused with the host preset's <c>models.dev</c> catalog.
/// </summary>
public interface IAccountModelCatalogProvider
{
    /// <summary>
    /// Raised when any account's cached model catalog or refresh status changes.
    /// </summary>
    event EventHandler? CatalogChanged;

    /// <summary>
    /// Returns the current catalog state for <paramref name="accountId"/> without triggering network I/O.
    /// </summary>
    AccountModelCatalogState GetCatalog(string? accountId);

    /// <summary>
    /// Refreshes the cached model catalog for <paramref name="accountId"/>.
    /// </summary>
    Task RefreshCatalogAsync(string? accountId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Thread-safe host registry of <see cref="IAuthenticationProvider"/> extensions.
/// </summary>
public interface IAuthenticationProviderRegistry
{
    /// <summary>
    /// Gets a snapshot of all currently registered authentication providers.
    /// </summary>
    IReadOnlyList<IAuthenticationProvider> Providers { get; }

    /// <summary>
    /// Raised when providers are registered or unregistered.
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Attempts to look up a registered provider by <paramref name="providerId"/>.
    /// </summary>
    bool TryGetProvider(string? providerId, [NotNullWhen(true)] out IAuthenticationProvider? provider);

    /// <summary>
    /// Registers <paramref name="provider"/> on behalf of <paramref name="context"/> and returns an unregister handle.
    /// </summary>
    IAsyncDisposable Register(IModContext context, IAuthenticationProvider provider);
}
