using System.Globalization;
using Everywhere.Collections;
using Everywhere.Modding;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Packaging;
using Everywhere.Utilities;
using Tabler.Avalonia;

namespace Everywhere.ViewModels;

/// <summary>
/// Classifies the visual severity and state of a mod card's top-right corner status badge.
/// </summary>
public enum ModCornerBadgeKind
{
    None,
    Active,
    Disabled,
    Transitioning,
    PendingRestart,
    Update,
    Warning,
    Error
}

/// <summary>
/// Immutable presentation snapshot for a mod card's top-right corner status badge.
/// </summary>
public sealed record ModCornerBadge(
    ModCornerBadgeKind Kind,
    TablerIconKind Icon,
    IDynamicLocaleKey? ToolTipKey
)
{
    public bool IsActive => Kind == ModCornerBadgeKind.Active;

    public bool IsPendingRestart => Kind == ModCornerBadgeKind.PendingRestart;

    public bool IsUpdate => Kind == ModCornerBadgeKind.Update;

    public bool IsWarning => Kind == ModCornerBadgeKind.Warning;

    public bool IsError => Kind == ModCornerBadgeKind.Error;
}

/// <summary>
/// Classifies the runtime status badge displayed in the mod detail header and action menu.
/// </summary>
public enum ModStatusBadgeKind
{
    None,
    Active,
    Inactive,
    Transitioning,
    PendingRestart,
    Warning,
    Error
}

/// <summary>
/// Immutable presentation snapshot for a mod's runtime or compatibility status badge.
/// </summary>
public sealed record ModStatusBadge(ModStatusBadgeKind Kind, IDynamicLocaleKey TextKey)
{
    public bool IsTransitioning => Kind == ModStatusBadgeKind.Transitioning;

    public bool IsPendingRestart => Kind == ModStatusBadgeKind.PendingRestart;

    public bool IsWarning => Kind == ModStatusBadgeKind.Warning;

    public bool IsError => Kind == ModStatusBadgeKind.Error;
}

/// <summary>
/// Immutable presentation snapshot describing source trust and signature verification for a mod.
/// </summary>
public sealed record ModVerificationInfo(
    TablerIconKind Icon,
    IDynamicLocaleKey BadgeKey,
    IDynamicLocaleKey TextKey,
    bool IsTrusted = false,
    bool IsWarning = false,
    bool IsFirstPartyVerified = false
);

/// <summary>
/// Describes the verification icon badge displayed next to a source name inside the install confirmation dialog.
/// </summary>
public sealed record ModSourceBadge(TablerIconKind Icon, bool IsTrusted, bool IsWarning);

/// <summary>
/// Represents one supplementary footer note displayed in a mod hover card or action flyout.
/// </summary>
public sealed record ModToolTipNote(TablerIconKind Icon, IDynamicLocaleKey TextKey, bool IsWarning = false);

/// <summary>
/// Classifies the severity level of a detail-pane notice banner.
/// </summary>
public enum ModNoticeSeverity
{
    Info,
    Warning,
    Error
}

/// <summary>
/// Represents a warning, error, or informational guidance banner displayed above a mod's detail tabs.
/// </summary>
public sealed record ModNoticeItem(
    IDynamicLocaleKey TitleKey,
    IDynamicLocaleKey SummaryKey,
    string? TechnicalDetail,
    bool IsError,
    ModNoticeSeverity? SeverityOverride = null,
    IDynamicLocaleKey? ActionLabelKey = null,
    string? TargetSourceId = null
)
{
    /// <summary>
    /// Gets the effective severity of this notice.
    /// </summary>
    public ModNoticeSeverity Severity => SeverityOverride ?? (IsError ? ModNoticeSeverity.Error : ModNoticeSeverity.Warning);

    /// <summary>
    /// Gets whether this notice is informational only and should not mark list cards with warnings.
    /// </summary>
    public bool IsInfo => Severity == ModNoticeSeverity.Info;

    /// <summary>
    /// Gets whether an inline source-switch action button should be displayed alongside the notice text.
    /// </summary>
    public bool HasAction => !string.IsNullOrWhiteSpace(TargetSourceId) && ActionLabelKey is not null;

    /// <summary>
    /// Gets the Tabler icon matching the notice severity.
    /// </summary>
    public TablerIconKind IconKind => Severity switch
    {
        ModNoticeSeverity.Error => TablerIconKind.AlertCircle,
        ModNoticeSeverity.Info => TablerIconKind.InfoCircle,
        _ => TablerIconKind.AlertTriangle
    };
}

/// <summary>
/// Represents one icon-paired metadata or verification item displayed in the detail header subtitle row.
/// </summary>
public sealed record ModHeaderMetaItem(
    TablerIconKind Icon,
    IDynamicLocaleKey TextKey,
    IDynamicLocaleKey? ToolTipKey = null,
    bool IsTrusted = false,
    bool IsWarning = false
);

/// <summary>
/// Represents one selectable repository source entry in the detail-pane source switcher flyout.
/// </summary>
public sealed record ModSourceSwitchOption(
    string SourceId,
    IDynamicLocaleKey SourceNameKey,
    IDynamicLocaleKey VersionLabelKey,
    TablerIconKind VerificationIcon,
    bool IsTrusted,
    bool IsWarning,
    bool IsCurrent,
    bool IsCompatible,
    bool CanSelect
);

/// <summary>
/// Represents one metadata key/value entry inside the Overview details card.
/// </summary>
public sealed record ModMetadataField(
    IDynamicLocaleKey LabelKey,
    string? Value,
    IDynamicLocaleKey? LocalizedValueKey = null,
    bool IsMonospace = false,
    IReadOnlyBindableList<ModSourceSwitchOption>? SourceOptions = null
)
{
    /// <summary>
    /// Gets whether this metadata row exposes selectable repository sources.
    /// </summary>
    public bool HasSourceOptions => SourceOptions is { Count: > 0 };

    /// <summary>
    /// Gets whether a non-interactive localized label should be displayed instead of a source switcher trigger.
    /// </summary>
    public bool HasStaticLocalizedValue => LocalizedValueKey is not null && !HasSourceOptions;
}

/// <summary>
/// Represents a declared logical mod dependency displayed in the Overview details sidebar.
/// </summary>
public sealed record ModDependencyDisplayItem(
    string Id,
    IDynamicLocaleKey VersionLabelKey
);

/// <summary>
/// Computes source trust badges, verification snapshots, and repository metric chips shared across mod views.
/// </summary>
public static class ModTrustPresentation
{
    /// <summary>
    /// Computes the verification badge and tooltip snapshot for a mod and its owning source.
    /// </summary>
    public static ModVerificationInfo ComputeVerification(
        string modId,
        string sourceId,
        IDynamicLocaleKey sourceDisplayNameKey,
        ModResolvedCatalogItem? catalog,
        ModSourceInfo? configuredSource,
        ModRemoteSourceProbeResult? ephemeralProbe)
    {
        var effectiveSource = configuredSource ?? catalog?.Source;
        var isSigned = ephemeralProbe?.IsSigned ??
            effectiveSource?.IsSignatureRequired == true ||
            !string.IsNullOrWhiteSpace(effectiveSource?.PublicKey) ||
            !string.IsNullOrWhiteSpace(catalog?.Index.PublicKey);

        if (ephemeralProbe is null)
        {
            switch (sourceId)
            {
                case ModManager.BuiltInSourceId:
                    var builtInKey = new DynamicLocaleKey(LocaleKey.ModPage_Verification_BuiltIn);
                    return new ModVerificationInfo(
                        TablerIconKind.RosetteDiscountCheck,
                        builtInKey,
                        builtInKey,
                        IsTrusted: true,
                        IsFirstPartyVerified: true);
                case ModManager.OfficialSourceId when isSigned && ModManager.IsReservedSourceId(modId):
                    return new ModVerificationInfo(
                        TablerIconKind.RosetteDiscountCheck,
                        new DynamicLocaleKey(LocaleKey.ModPage_VerificationBadge_OfficialFirstParty),
                        new DynamicLocaleKey(LocaleKey.ModPage_Verification_OfficialFirstParty),
                        IsTrusted: true,
                        IsFirstPartyVerified: true);
                case ModManager.OfficialSourceId when isSigned:
                    return new ModVerificationInfo(
                        TablerIconKind.Users,
                        new DynamicLocaleKey(LocaleKey.ModPage_VerificationBadge_CommunityOfficialFeed),
                        new DynamicLocaleKey(LocaleKey.ModPage_Verification_CommunityOfficialFeed));
                case ModStateRecord.LocalZipSourceId:
                    return new ModVerificationInfo(
                        TablerIconKind.Package,
                        new DynamicLocaleKey(LocaleKey.ModPage_VerificationBadge_LocalArchive),
                        new DynamicLocaleKey(LocaleKey.ModPage_Verification_LocalArchive));
                case ModStateRecord.LocalDirectorySourceId:
                    return new ModVerificationInfo(
                        TablerIconKind.FolderCode,
                        new DynamicLocaleKey(LocaleKey.ModPage_VerificationBadge_LocalDirectory),
                        new DynamicLocaleKey(LocaleKey.ModPage_Verification_LocalDirectory));
            }
        }

        return isSigned
            ? new ModVerificationInfo(
                TablerIconKind.ShieldCheck,
                new FormattedDynamicLocaleKey(LocaleKey.ModPage_VerificationBadge_CustomSigned, sourceDisplayNameKey),
                new FormattedDynamicLocaleKey(LocaleKey.ModPage_Verification_CustomSigned, sourceDisplayNameKey))
            : new ModVerificationInfo(
                TablerIconKind.ShieldExclamation,
                new FormattedDynamicLocaleKey(LocaleKey.ModPage_VerificationBadge_UnsignedSource, sourceDisplayNameKey),
                new FormattedDynamicLocaleKey(LocaleKey.ModPage_Verification_UnsignedSource, sourceDisplayNameKey),
                IsWarning: true);
    }

    /// <summary>
    /// Computes the source-level verification icon badge shown ahead of a source name in confirmation views.
    /// </summary>
    public static ModSourceBadge? ComputeSourceBadge(string sourceId, bool isSigned)
    {
        return sourceId switch
        {
            ModManager.BuiltInSourceId => new ModSourceBadge(TablerIconKind.RosetteDiscountCheck, IsTrusted: true, IsWarning: false),
            ModManager.OfficialSourceId when isSigned => new ModSourceBadge(TablerIconKind.RosetteDiscountCheck, IsTrusted: true, IsWarning: false),
            ModStateRecord.LocalZipSourceId or ModStateRecord.LocalDirectorySourceId => null,
            _ when isSigned => new ModSourceBadge(TablerIconKind.ShieldCheck, IsTrusted: false, IsWarning: false),
            _ => new ModSourceBadge(TablerIconKind.ShieldExclamation, IsTrusted: false, IsWarning: true)
        };
    }

    /// <summary>
    /// Appends declared numeric repository sort metrics (such as download counts) as header metadata chips.
    /// </summary>
    internal static void AppendSortMetricChips(
        List<ModHeaderMetaItem> items,
        ModIndex? catalogIndex,
        ModIndexEntry? catalogEntry)
    {
        if (catalogEntry?.Metadata.SortValues is not { Count: > 0 } sortValues) return;

        foreach (var (metricKey, metricValue) in sortValues)
        {
            if (!metricValue.HasValue) continue;

            var metricTitle = ResolveSortKeyTitle(catalogIndex, metricKey);
            var formattedValue = Humanizer.HumanizeNumber(metricValue.Value, "0.#", CultureInfo.CurrentUICulture);
            var exactToolTip = new DirectLocaleKey($"{metricTitle}: {metricValue.Value.ToString("N0", CultureInfo.CurrentUICulture)}");
            if (IsDownloadsMetricKey(metricKey))
            {
                items.Add(new ModHeaderMetaItem(TablerIconKind.Download, new DirectLocaleKey(formattedValue), exactToolTip));
            }
            else
            {
                items.Add(
                    new ModHeaderMetaItem(
                        TablerIconKind.ChartHistogram,
                        new DirectLocaleKey($"{metricTitle}: {formattedValue}"),
                        exactToolTip));
            }
        }
    }

    private static string ResolveSortKeyTitle(ModIndex? catalogIndex, string metricKey)
    {
        return catalogIndex?.Metadata.SortKeys.TryGetValue(metricKey, out var decl) == true && decl.Title.Count > 0
            ? ModLocalizedText.Resolve(decl.Title, metricKey)
            : metricKey;
    }

    private static bool IsDownloadsMetricKey(string key) =>
        string.Equals(key, "downloads", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "download_count", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "installs", StringComparison.OrdinalIgnoreCase);
}
