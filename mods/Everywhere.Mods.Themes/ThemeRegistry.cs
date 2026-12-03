using Everywhere.Utilities;
using ZLinq;

namespace Everywhere.Mods.Themes;

/// <summary>
/// Thread-safe public registry where built-in presets, JSON theme files, and third-party mods
/// register <see cref="ThemeDefinition"/> entries.
/// </summary>
public static class ThemeRegistry
{
    private readonly record struct RegisteredEntry(
        ThemeDefinition Theme,
        long Order,
        int RegistrationToken
    );

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, RegisteredEntry> Entries = new(StringComparer.OrdinalIgnoreCase);

    private static long _nextOrder;
    private static int _nextToken = 1;

    /// <summary>
    /// Raised after one or more themes are added or removed.
    /// </summary>
    public static event EventHandler? Changed;

    /// <summary>
    /// Registers a single custom theme and returns a handle that removes it on disposal.
    /// </summary>
    /// <remarks>
    /// Mods consuming <c>everywhere.themes</c> should pass the returned handle to
    /// <see cref="Everywhere.Modding.Abstractions.IModContext.Register(object)"/> so hot unload removes their themes cleanly.
    /// </remarks>
    public static IDisposable RegisterTheme(ThemeDefinition theme) => RegisterThemes([theme]);

    /// <summary>
    /// Registers a batch of themes atomically and returns a handle that removes all of them on disposal.
    /// </summary>
    public static IDisposable RegisterThemes(IEnumerable<ThemeDefinition> themes)
    {
        ArgumentNullException.ThrowIfNull(themes);

        var items = themes.ToArray();
        foreach (var theme in items)
        {
            ValidateTheme(theme);
        }

        if (items.Length == 0)
        {
            return Disposable.Empty;
        }

        int token;
        lock (Gate)
        {
            token = _nextToken++;
            var addedIds = new List<string>(items.Length);

            try
            {
                foreach (var theme in items)
                {
                    if (Entries.ContainsKey(theme.Id))
                    {
                        throw new ArgumentException($"A theme with ID '{theme.Id}' is already registered.", nameof(themes));
                    }

                    Entries.Add(theme.Id, new RegisteredEntry(theme, _nextOrder++, token));
                    addedIds.Add(theme.Id);
                }
            }
            catch
            {
                foreach (var id in addedIds)
                {
                    Entries.Remove(id);
                }

                throw;
            }
        }

        Changed?.Invoke(null, EventArgs.Empty);
        return new RegistrationHandle(token);
    }

    /// <summary>
    /// Atomically replaces the entries owned by <paramref name="previousRegistration"/> with <paramref name="themes"/>,
    /// validating all incoming themes and conflict constraints before mutating the registry and emitting at most
    /// one change notification for the committed final set.
    /// </summary>
    public static IDisposable ReplaceThemes(IDisposable? previousRegistration, IEnumerable<ThemeDefinition> themes)
    {
        ArgumentNullException.ThrowIfNull(themes);

        var items = themes.ToArray();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var theme in items)
        {
            ValidateTheme(theme);
            if (!seenIds.Add(theme.Id.Trim()))
            {
                throw new ArgumentException($"Duplicate theme ID '{theme.Id}' in replacement set.", nameof(themes));
            }
        }

        RegistrationHandle? previousHandle = null;
        if (previousRegistration is not null && !ReferenceEquals(previousRegistration, Disposable.Empty))
        {
            previousHandle = previousRegistration as RegistrationHandle
                ?? throw new ArgumentException("Unrecognized theme registration handle.", nameof(previousRegistration));
        }

        var hasChanged = false;
        int? nextToken = null;

        lock (Gate)
        {
            var previousToken = previousHandle is { IsDisposed: false } activeHandle
                ? activeHandle.Token
                : (int?)null;

            foreach (var theme in items)
            {
                if (Entries.TryGetValue(theme.Id, out var existing) && existing.RegistrationToken != previousToken)
                {
                    throw new ArgumentException($"A theme with ID '{theme.Id}' is already registered.", nameof(themes));
                }
            }

            if (previousToken is { } tokenToRemove && previousHandle!.TryClaimDisposal())
            {
                var keysToRemove = Entries
                    .AsValueEnumerable()
                    .Where(pair => pair.Value.RegistrationToken == tokenToRemove)
                    .Select(pair => pair.Key)
                    .ToArray();

                foreach (var key in keysToRemove)
                {
                    Entries.Remove(key);
                    hasChanged = true;
                }
            }

            if (items.Length > 0)
            {
                var token = _nextToken++;
                nextToken = token;
                foreach (var theme in items)
                {
                    Entries.Add(theme.Id, new RegisteredEntry(theme, _nextOrder++, token));
                }

                hasChanged = true;
            }
        }

        if (hasChanged)
        {
            Changed?.Invoke(null, EventArgs.Empty);
        }

        return nextToken is { } allocated ? new RegistrationHandle(allocated) : Disposable.Empty;
    }

    /// <summary>
    /// Returns all currently registered themes, optionally filtered by polarity variant.
    /// </summary>
    public static IReadOnlyList<ThemeDefinition> GetThemes(ThemeBaseVariant? variant = null)
    {
        lock (Gate)
        {
            return Entries.Values
                .AsValueEnumerable()
                .Where(entry => variant is null || entry.Theme.Variant == variant.Value)
                .OrderBy(entry => entry.Theme.IsHostDefault ? 0 : entry.Theme.IsCustomJson ? 2 : 1)
                .ThenBy(entry => entry.Order)
                .Select(entry => entry.Theme)
                .ToArray();
        }
    }

    /// <summary>
    /// Finds a registered theme by identifier, or returns <see langword="null"/> when absent.
    /// </summary>
    public static ThemeDefinition? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        lock (Gate)
        {
            return Entries.TryGetValue(id.Trim(), out var entry) ? entry.Theme : null;
        }
    }

    private static void ValidateTheme(ThemeDefinition theme)
    {
        ArgumentNullException.ThrowIfNull(theme);

        if (string.IsNullOrWhiteSpace(theme.Id))
        {
            throw new ArgumentException("Theme ID cannot be empty.", nameof(theme));
        }

        if (!theme.IsHostDefault &&
            (string.Equals(theme.Id, BuiltInThemes.DefaultLightId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(theme.Id, BuiltInThemes.DefaultDarkId, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"Theme ID '{theme.Id}' is reserved for the built-in default.", nameof(theme));
        }
    }

    private static void UnregisterByToken(int token)
    {
        var hasRemoved = false;
        lock (Gate)
        {
            var keysToRemove = Entries
                .AsValueEnumerable()
                .Where(pair => pair.Value.RegistrationToken == token)
                .Select(pair => pair.Key)
                .ToArray();

            foreach (var key in keysToRemove)
            {
                Entries.Remove(key);
                hasRemoved = true;
            }
        }

        if (hasRemoved)
        {
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    private sealed class RegistrationHandle(int token) : IDisposable
    {
        private int _isDisposed;

        internal int Token => token;

        internal bool IsDisposed => Volatile.Read(ref _isDisposed) != 0;

        internal bool TryClaimDisposal() => Interlocked.Exchange(ref _isDisposed, 1) == 0;

        public void Dispose()
        {
            if (!TryClaimDisposal())
            {
                return;
            }

            UnregisterByToken(token);
        }
    }
}
