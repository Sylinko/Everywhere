using System.Globalization;

namespace Everywhere.AI;

/// <summary>
/// Represents a brand-level grouping of one or more <see cref="ModelProviderTemplate"/> entries
/// (for example, regional or billing-plan variants of the same provider).
/// </summary>
public sealed class PresetModelProviderGroup
{
    public string GroupId { get; }

    public IDynamicLocaleKey DisplayNameKey { get; }

    public string? DarkIconUrl { get; }

    public string? LightIconUrl { get; }

    public IDynamicLocaleKey? BadgeKey { get; }

    public IReadOnlyList<ModelProviderTemplate> Variants { get; }

    public bool HasMultipleVariants => Variants.Count > 1;

    internal PresetModelProviderGroup(IReadOnlyList<ModelProviderTemplate> variants)
    {
        ArgumentOutOfRangeException.ThrowIfZero(variants.Count);

        var primary = variants[0];
        GroupId = primary.EffectiveGroupId;
        DisplayNameKey = primary.EffectiveGroupDisplayNameKey;
        DarkIconUrl = primary.DarkIconUrl;
        LightIconUrl = primary.LightIconUrl;
        BadgeKey = primary.BadgeKey;
        Variants = variants;
    }

    /// <summary>
    /// Returns whether this brand group or any of its variants matches the given search query.
    /// </summary>
    public bool MatchesQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;

        var trimmed = query.Trim();
        if (Contains(GroupId, trimmed) || Contains(DisplayNameKey.ToString(), trimmed))
        {
            return true;
        }

        foreach (var variant in Variants)
        {
            if (MatchesVariant(variant, trimmed)) return true;
        }

        return false;
    }

    /// <summary>
    /// Returns whether a single <paramref name="variant"/> matches the normalized <paramref name="query"/>
    /// by ID, localized display or variant names, endpoint, or search keywords.
    /// </summary>
    public static bool MatchesVariant(ModelProviderTemplate variant, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;

        var trimmed = query.Trim();
        if (Contains(variant.Id, trimmed) ||
            Contains(variant.DisplayNameKey.ToString(), trimmed) ||
            Contains(variant.VariantDisplayNameKey?.ToString(), trimmed) ||
            Contains(variant.Endpoint, trimmed))
        {
            return true;
        }

        if (variant.SearchKeywords is { } keywords)
        {
            foreach (var keyword in keywords)
            {
                if (Contains(keyword, trimmed)) return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves the preferred variant when selecting this brand group as a whole.
    /// Preserves <paramref name="currentSelection"/> if it already belongs to this group.
    /// </summary>
    public ModelProviderTemplate GetDefaultVariant(ModelProviderTemplate? currentSelection)
    {
        if (currentSelection is not null)
        {
            foreach (var variant in Variants)
            {
                if (variant.Equals(currentSelection)) return variant;
            }
        }

        if (Variants.Count == 1) return Variants[0];

        if (CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var variant in Variants)
            {
                if (variant.Id.EndsWith("-cn", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(variant.Id, "zhipuai", StringComparison.OrdinalIgnoreCase))
                {
                    return variant;
                }
            }
        }

        return Variants[0];
    }

    private static bool Contains(string? candidate, string query) =>
        candidate is not null && candidate.Contains(query, StringComparison.OrdinalIgnoreCase);
}