using Everywhere.Modding.Hosting;

namespace Everywhere.Modding;

/// <summary>
/// Maps host-owned <see cref="ModDiagnostic"/> codes and structured arguments into localized
/// persistent UI presentation keys while keeping raw diagnostic details separated for technical inspection.
/// </summary>
public static class ModDiagnosticFormatter
{
    /// <summary>
    /// Formats a <see cref="ModDiagnostic"/> into a localized title, localized summary, raw technical detail, and severity flag.
    /// </summary>
    public static ModDiagnosticPresentation Format(ModDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        var technicalDetail = string.IsNullOrWhiteSpace(diagnostic.Detail) ? null : diagnostic.Detail.Trim();
        var args = diagnostic.Arguments;

        return diagnostic.Code switch
        {
            "ModBinaryIncompatible" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_ModIncompatibleBinary),
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_ModIncompatibleBinary_Summary),
                technicalDetail,
                IsError: true),
            "ModInitializeFailed" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_ModInitializeFailed),
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_ModInitializeFailed_Summary),
                technicalDetail,
                IsError: true),
            "ModInitializeCleanupFailed" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_ModInitializeCleanupFailed),
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_ModInitializeCleanupFailed_Summary),
                technicalDetail,
                IsError: true),
            "ModRetirementFailed" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_ModRetirementFailed),
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_ModRetirementFailed_Summary),
                technicalDetail,
                IsError: true),
            "DependencyDisabled" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_DependencyFailed),
                args.Count > 0
                    ? new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_Diagnostic_DependencyDisabled_Summary,
                        new DirectLocaleKey(args[0]))
                    : new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_DependencyFailed_Summary),
                technicalDetail,
                IsError: true),
            "DependencyFailed" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_DependencyFailed),
                args.Count > 0
                    ? new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_Diagnostic_DependencyFailed_WithTargets_Summary,
                        new DirectLocaleKey(string.Join(", ", args)))
                    : new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_DependencyFailed_Summary),
                technicalDetail,
                IsError: true),
            "MissingDependency" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_DependencyFailed),
                args.Count >= 2
                    ? new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_Diagnostic_MissingDependency_WithVersion_Summary,
                        new DirectLocaleKey(args[0]),
                        new DirectLocaleKey(args[1]))
                    : args.Count == 1
                        ? new FormattedDynamicLocaleKey(
                            LocaleKey.ModPage_Diagnostic_MissingDependency_Summary,
                            new DirectLocaleKey(args[0]))
                        : new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_DependencyFailed_Summary),
                technicalDetail,
                IsError: true),
            "InvalidDependencyMapping" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_DependencyFailed),
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_DependencyFailed_Summary),
                technicalDetail,
                IsError: true),
            "LocalImportFailed" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_LocalImportFailed),
                args.Count > 0
                    ? new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_Diagnostic_LocalImportFailed_WithTarget_Summary,
                        new DirectLocaleKey(args[0]))
                    : new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_LocalImportFailed_Summary),
                technicalDetail,
                IsError: true),
            "AssemblyPreparationFailed" or "InvalidEntryType" or "PreflightFailed"
                or "MissingHostAsset" or "AmbiguousHostAsset" or "MissingModContract"
                or "InvalidHostDependencies" or "InvalidPackagePath"
                or "DevModImportFailed" or "DevModNotFound" or "ModStartupFailed" => new ModDiagnosticPresentation(
                    new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_LoadFailed),
                    new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_LoadFailed_Summary),
                    technicalDetail,
                    IsError: true),
            "AssemblyConflict" or "SharedBindingConflict" or "AssemblyCycle"
                or "ModCycle" or "DuplicateMod" => new ModDiagnosticPresentation(
                    new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_Conflict),
                    new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_Conflict_Summary),
                    technicalDetail,
                    IsError: true),
            "IncompatibleHost" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_IncompatibleHost),
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_IncompatibleHost_Summary),
                technicalDetail,
                IsError: true),
            "ModRevoked" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_ModRevoked),
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_ModRevoked_Summary),
                technicalDetail,
                IsError: true),
            "InstallationMissing" or "PendingUpdateMissing" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_InstallationMissing),
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_InstallationMissing_Summary),
                technicalDetail,
                IsError: true),
            "LocalDirectoryMissing" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_LocalDirectoryIssue),
                args.Count > 0
                    ? new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_Diagnostic_LocalDirectoryMissing_WithPath_Summary,
                        new DirectLocaleKey(args[0]))
                    : new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_LocalDirectoryMissing_Summary),
                technicalDetail,
                IsError: false),
            "LocalDirectoryIdMismatch" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_LocalDirectoryIssue),
                args.Count >= 2
                    ? new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_Diagnostic_LocalDirectoryIdMismatch_Summary,
                        new DirectLocaleKey(args[0]),
                        new DirectLocaleKey(args[1]))
                    : new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_LocalDirectorySyncFailed_Summary),
                technicalDetail,
                IsError: true),
            "LocalDirectorySyncFailed" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_LocalDirectoryIssue),
                args.Count > 0
                    ? new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_Diagnostic_LocalDirectorySyncFailed_WithPath_Summary,
                        new DirectLocaleKey(args[0]))
                    : new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_LocalDirectorySyncFailed_Summary),
                technicalDetail,
                IsError: true),
            "CollectionUnconfirmed" or "AssemblyCleanupFailed" or "AssemblyCleanupTimedOut" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_PendingUnload),
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_PendingUnload_Summary),
                technicalDetail,
                IsError: false),
            "SelfRetirementBlocked" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_SelfRetirementBlocked),
                CreateSelfRetirementBlockedMessageKey(args),
                technicalDetail,
                IsError: true),
            "StatePersistenceFailed" => new ModDiagnosticPresentation(
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_StatePersistenceFailed),
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_StatePersistenceFailed_Summary),
                technicalDetail,
                IsError: true),
            _ => new ModDiagnosticPresentation(
                new FormattedDynamicLocaleKey(LocaleKey.ModPage_Diagnostic_Generic, new DirectLocaleKey(diagnostic.Code)),
                new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_Generic_Summary),
                technicalDetail,
                IsError: true)
        };
    }

    /// <summary>
    /// Creates the localized persistent message key for rejecting self-retirement during an active mod call.
    /// </summary>
    public static IDynamicLocaleKey CreateSelfRetirementBlockedMessageKey(IReadOnlyList<string> blockedModIds) =>
        blockedModIds.Count > 0
            ? new FormattedDynamicLocaleKey(
                LocaleKey.ModPage_Diagnostic_SelfRetirementBlocked_WithMods_Summary,
                new DirectLocaleKey(string.Join(", ", blockedModIds)))
            : new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_SelfRetirementBlocked_Summary);

    /// <summary>
    /// Resolves the most descriptive localized message key for a <see cref="ModOperationResult"/>.
    /// </summary>
    public static IDynamicLocaleKey? CreateOperationMessageKey(ModOperationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.MessageKey is { } explicitKey)
        {
            return explicitKey;
        }

        if (result.Diagnostics.Count > 0)
        {
            return Format(result.Diagnostics[0]).SummaryKey;
        }

        return result.Status == ModOperationStatus.RestartRequired
            ? new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_PendingUnload_Summary)
            : null;
    }

    /// <summary>
    /// Represents localized UI text keys and separate raw diagnostic detail for a <see cref="ModDiagnostic"/>.
    /// </summary>
    public sealed record ModDiagnosticPresentation(
        IDynamicLocaleKey TitleKey,
        IDynamicLocaleKey SummaryKey,
        string? TechnicalDetail,
        bool IsError
    );
}
