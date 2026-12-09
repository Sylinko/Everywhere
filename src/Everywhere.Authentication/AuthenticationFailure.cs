using System.Net;

namespace Everywhere.Authentication;

/// <summary>
/// Describes the recovery action for callers; it does not itself authorize replaying a request.
/// </summary>
public enum AuthenticationRecovery
{
    /// <summary>
    /// A transient or unclassified failure that the caller's retry policy must evaluate.
    /// </summary>
    RetryLater,

    /// <summary>
    /// The account needs an explicit sign-in before it can be used again.
    /// </summary>
    SignIn,

    /// <summary>
    /// The user must grant the capabilities required by the operation.
    /// </summary>
    RequestConsent,

    /// <summary>
    /// Client registration, transport, or endpoint configuration requires correction.
    /// </summary>
    Configuration,

    /// <summary>
    /// The account protocol cannot perform the requested operation or option.
    /// </summary>
    UnsupportedCapability,

    /// <summary>
    /// The account's provider-defined usage allowance has been exhausted.
    /// </summary>
    UsageLimit,

    /// <summary>
    /// The account is not eligible for the requested provider feature.
    /// </summary>
    Ineligible,

    /// <summary>
    /// The provider denied access to the requested resource.
    /// </summary>
    PermissionDenied,

    /// <summary>
    /// Protected credentials could not be read, persisted, or removed reliably.
    /// </summary>
    Storage
}

/// <summary>
/// Describes what is known about a failed token exchange, independently of the suggested recovery action.
/// A successful exchange returns validated credentials instead of a failure outcome.
/// </summary>
public enum TokenExchangeOutcome
{
    /// <summary>
    /// The exchange may have succeeded; the previous refresh token must not be reused.
    /// </summary>
    Unknown,

    /// <summary>
    /// The operation failed before dispatching the token request.
    /// </summary>
    NotDispatched,

    /// <summary>
    /// A recognized OAuth failure response confirms that the exchange was rejected.
    /// This does not imply that the credential remains valid or that retry is appropriate.
    /// </summary>
    Rejected
}

/// <summary>
/// Carries recovery information without raw provider bodies, tokens, or exception details.
/// </summary>
/// <param name="Recovery">The recovery category to map into the caller's error pipeline.</param>
/// <param name="Code">A stable, non-sensitive diagnostic identifier.</param>
/// <param name="Status">The HTTP status when a response was received.</param>
/// <param name="RequestId">A sanitized provider request identifier, if available.</param>
/// <param name="Parameter">A sanitized parameter or terminal-reason identifier, if available.</param>
/// <param name="BodyShape">A coarse response-shape label, never the response body.</param>
/// <param name="ExchangeOutcome">Token exchange certainty; null for failures outside a token exchange.</param>
/// <param name="Detail">A bounded, sanitized provider diagnostic message with control characters and secret patterns stripped.</param>
public sealed record AuthenticationFailure(
    AuthenticationRecovery Recovery,
    string Code,
    HttpStatusCode? Status = null,
    string? RequestId = null,
    string? Parameter = null,
    string? BodyShape = null,
    TokenExchangeOutcome? ExchangeOutcome = null,
    string? Detail = null
);

/// <summary>
/// Exposes a classified authentication failure without retaining an unsafe inner exception.
/// </summary>
/// <param name="failure">The safe diagnostic and recovery information.</param>
public sealed class AuthenticationException(AuthenticationFailure failure) : Exception($"Authentication operation failed: {failure.Code}.")
{
    /// <summary>
    /// Gets the recovery information for presentation and request error classification.
    /// </summary>
    public AuthenticationFailure Failure { get; } = failure;
}

/// <summary>
/// Describes whether the current credential state can be recovered safely after restart.
/// </summary>
public enum CredentialPersistence
{
    /// <summary>
    /// Storage reflects the last confirmed credential write or local deletion.
    /// </summary>
    Durable,

    /// <summary>
    /// Credentials remain usable in memory, but persistence failed and stale storage was deleted.
    /// </summary>
    MemoryOnly,

    /// <summary>
    /// Storage may still contain stale credentials because cleanup was not confirmed.
    /// </summary>
    CleanupIncomplete
}

/// <summary>
/// Projects session state without exposing credentials or protected provider metadata.
/// </summary>
/// <param name="Lifetime">The request fence, advanced by replacement, stop, or terminal renewal failure.</param>
/// <param name="CredentialRevision">The active token revision, changed by rotation independently of lifetime.</param>
/// <param name="Connected">Whether valid credentials are currently loaded in the session.</param>
/// <param name="Persistence">Whether protected storage agrees with the in-memory session state.</param>
/// <param name="Failure">The most recent operational failure, including non-terminal storage failures.</param>
public sealed record SessionSnapshot(
    long Lifetime,
    Guid? CredentialRevision,
    bool Connected,
    CredentialPersistence Persistence,
    AuthenticationFailure? Failure
);

/// <summary>
/// Reports local cleanup and remote revocation independently; either can succeed without the other.
/// </summary>
/// <param name="LocalCleanupConfirmed">Whether protected credential deletion was confirmed.</param>
/// <param name="RemoteRevocationConfirmed">Whether the provider callback confirmed revocation, or no credential needed it.</param>
/// <param name="Failure">The retained cleanup or revocation failure, if any.</param>
public sealed record SignOutResult(
    bool LocalCleanupConfirmed,
    bool RemoteRevocationConfirmed,
    AuthenticationFailure? Failure
);

/// <summary>
/// Restricts provider-supplied diagnostic identifiers to a bounded character set.
/// </summary>
public static class SafeDiagnostics
{
    /// <summary>
    /// Returns an identifier of at most 128 permitted ASCII characters, or null if invalid.
    /// This checks syntax only; callers must never pass tokens or arbitrary response text.
    /// </summary>
    public static string? Identifier(string? value) =>
        value is { Length: > 0 and <= 128 } &&
        value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.' or '[' or ']')
            ? value
            : null;

    /// <summary>
    /// Returns a bounded single-line provider diagnostic message with control characters removed, or null if empty.
    /// Rejects strings containing common secret token prefixes.
    /// </summary>
    public static string? Message(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var trimmed = value.Trim();
        if (trimmed.Contains("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("sk-", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        const int maxLength = 256;
        Span<char> buffer = stackalloc char[Math.Min(trimmed.Length, maxLength)];
        var count = 0;
        var previousWasWhitespace = false;
        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                if (!previousWasWhitespace && count > 0)
                {
                    if (count >= maxLength) break;
                    buffer[count++] = ' ';
                    previousWasWhitespace = true;
                }

                continue;
            }

            if (count >= maxLength) break;
            buffer[count++] = ch;
            previousWasWhitespace = false;
        }

        return count == 0 ? null : new string(buffer[..count]).TrimEnd();
    }
}
