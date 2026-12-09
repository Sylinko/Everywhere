using Everywhere.Interop;
using Everywhere.Modding.Abstractions;

namespace Everywhere.Authentication;

/// <summary>
/// Provides mod-isolated <see cref="IProtectedStorage"/> instances whose encrypted envelopes live inside
/// the mod's <see cref="IModContext.DataDirectory"/> and whose master keys live under an isolated vault namespace.
/// </summary>
public static class ModProtectedStorageExtensions
{
    internal const string ModSecretServiceName = "com.sylinko.everywhere.mods";

    /// <summary>
    /// Creates an isolated <see cref="IProtectedStorage"/> owned by the mod activation.
    /// Envelopes are stored in <c>&lt;DataDirectory&gt;/credentials/&lt;scope&gt;</c> and encrypted with a
    /// per-mod master key in <c>com.sylinko.everywhere.mods</c>, strictly isolated from official Cloud and API key stores.
    /// </summary>
    /// <param name="context">The active mod context.</param>
    /// <param name="scope">Optional scope identifier separating multiple credential stores within the same mod.</param>
    public static IProtectedStorage CreateProtectedStorage(this IModContext context, string? scope = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        var normalizedScope = NormalizeScope(scope);
        var directory = Path.Combine(context.DataDirectory, "credentials", normalizedScope);
        var keyName = string.IsNullOrWhiteSpace(scope)
            ? $"mod:{context.ModId}"
            : $"mod:{context.ModId}:{normalizedScope}";

        return new EncryptedProtectedStorage(directory, ModSecretServiceName, keyName);
    }

    private static string NormalizeScope(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
        {
            return "default";
        }

        var trimmed = scope.Trim();
        if (trimmed is "." or ".." || trimmed.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Storage scope may not be '.' or contain parent directory segments ('..').",
                nameof(scope));
        }

        foreach (var ch in trimmed)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-'))
            {
                throw new ArgumentException(
                    "Storage scope may only contain ASCII letters, digits, '.', '_', and '-'.",
                    nameof(scope));
            }
        }

        return trimmed;
    }
}

/// <summary>
/// Removes OS vault master keys belonging to uninstalled mods whose data directories were deleted.
/// </summary>
internal static class ModProtectedStorageCleanup
{
    public static void DeleteKeysForMod(string modId)
    {
        if (string.IsNullOrWhiteSpace(modId))
        {
            return;
        }

        try
        {
            var store = NativeSecretStore.Instance;
            var exactKey = $"mod:{modId}";
            var scopedPrefix = $"mod:{modId}:";
            foreach (var account in store.EnumerateAccounts(ModProtectedStorageExtensions.ModSecretServiceName))
            {
                if (string.Equals(account, exactKey, StringComparison.Ordinal) ||
                    account.StartsWith(scopedPrefix, StringComparison.Ordinal))
                {
                    store.DeleteSecret(ModProtectedStorageExtensions.ModSecretServiceName, account);
                }
            }
        }
        catch
        {
            // Best-effort vault key cleanup; an unavailable or locked keyring must not block uninstall or reconciliation.
        }
    }
}
