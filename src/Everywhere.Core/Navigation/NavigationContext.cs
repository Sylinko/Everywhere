using System.Collections.ObjectModel;
using System.Web;

namespace Everywhere.Navigation;

/// <summary>
/// Represents parsed route segments and query parameters delivered to a view model upon navigation.
/// </summary>
public sealed class NavigationContext
{
    private static readonly IReadOnlyDictionary<string, string[]> EmptyQuery =
        new ReadOnlyDictionary<string, string[]>(new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Gets an empty <see cref="NavigationContext"/> instance with no segments or query parameters.
    /// </summary>
    public static NavigationContext Empty { get; } = new(string.Empty, [], EmptyQuery);

    /// <summary>
    /// Gets the full route string (including any query string) that triggered the navigation.
    /// </summary>
    public string RawRoute { get; }

    /// <summary>
    /// Gets the decoded route segments remaining after the matched navigation item.
    /// </summary>
    public IReadOnlyList<string> Segments { get; }

    /// <summary>
    /// Gets the case-insensitive query string parameters attached to the route.
    /// </summary>
    public IReadOnlyDictionary<string, string[]> Query { get; }

    /// <summary>
    /// Gets whether the route contains any query parameters.
    /// </summary>
    public bool HasQuery => Query.Count > 0;

    private NavigationContext(
        string rawRoute,
        IReadOnlyList<string> segments,
        IReadOnlyDictionary<string, string[]> query)
    {
        RawRoute = rawRoute;
        Segments = segments;
        Query = query;
    }

    /// <summary>
    /// Creates a <see cref="NavigationContext"/> from decoded segments and optional query parameters.
    /// </summary>
    public static NavigationContext Create(
        string rawRoute,
        IReadOnlyList<string> segments,
        IReadOnlyDictionary<string, string[]>? query = null)
    {
        if (string.IsNullOrEmpty(rawRoute) && segments.Count == 0 && (query is null || query.Count == 0))
        {
            return Empty;
        }

        return new NavigationContext(rawRoute, segments, query ?? EmptyQuery);
    }

    /// <summary>
    /// Splits a raw route string into its path portion and parsed case-insensitive query parameters.
    /// </summary>
    public static (string PathPart, IReadOnlyDictionary<string, string[]> Query) SplitRouteAndQuery(string route)
    {
        if (string.IsNullOrEmpty(route))
        {
            return (string.Empty, EmptyQuery);
        }

        var queryIndex = route.IndexOf('?');
        if (queryIndex < 0)
        {
            return (route, EmptyQuery);
        }

        var pathPart = route[..queryIndex];
        var rawQuery = route[(queryIndex + 1)..];
        var fragmentIndex = rawQuery.IndexOf('#');
        if (fragmentIndex >= 0)
        {
            rawQuery = rawQuery[..fragmentIndex];
        }

        if (string.IsNullOrEmpty(rawQuery))
        {
            return (pathPart, EmptyQuery);
        }

        var parsed = HttpUtility.ParseQueryString(rawQuery);
        if (parsed.Count == 0)
        {
            return (pathPart, EmptyQuery);
        }

        var dictionary = new Dictionary<string, string[]>(parsed.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var key in parsed.AllKeys)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            var values = parsed.GetValues(key);
            if (values is { Length: > 0 })
            {
                dictionary[key] = values;
            }
        }

        return dictionary.Count == 0
            ? (pathPart, EmptyQuery)
            : (pathPart, new ReadOnlyDictionary<string, string[]>(dictionary));
    }

    /// <summary>
    /// Returns the first non-empty query parameter value matching <paramref name="key"/>, or <see langword="null"/>.
    /// </summary>
    public string? GetQueryValue(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || !Query.TryGetValue(key, out var values))
        {
            return null;
        }

        return values.AsValueEnumerable().FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }

    /// <summary>
    /// Returns all query parameter values matching <paramref name="key"/>, or an empty list when absent.
    /// </summary>
    public IReadOnlyList<string> GetQueryValues(string key) =>
        !string.IsNullOrWhiteSpace(key) && Query.TryGetValue(key, out var values) ? values : [];
}
