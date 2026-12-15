using Avalonia.Controls;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Modding;
using Everywhere.Modding.Hosting.Management;

namespace Everywhere.Views.Modding;

/// <summary>
/// Displays the target mod transition, affected dependencies, and license terms awaiting user confirmation
/// inside an installation, update, downgrade, or source-switch dialog.
/// </summary>
public sealed partial class ModInstallConfirmForm : UserControl
{
    /// <summary>
    /// Defines the <see cref="LicenseViewerText"/> direct property.
    /// </summary>
    public static readonly DirectProperty<ModInstallConfirmForm, string?> LicenseViewerTextProperty =
        AvaloniaProperty.RegisterDirect<ModInstallConfirmForm, string?>(
            nameof(LicenseViewerText),
            owner => owner.LicenseViewerText);

    /// <summary>
    /// Defines the <see cref="ExpandedLicense"/> direct property.
    /// </summary>
    public static readonly DirectProperty<ModInstallConfirmForm, ModPageViewModel.ModInstallLicenseEntry?> ExpandedLicenseProperty =
        AvaloniaProperty.RegisterDirect<ModInstallConfirmForm, ModPageViewModel.ModInstallLicenseEntry?>(
            nameof(ExpandedLicense),
            owner => owner.ExpandedLicense);

    /// <summary>
    /// Defines the <see cref="IsHeroLicenseExpanded"/> direct property.
    /// </summary>
    public static readonly DirectProperty<ModInstallConfirmForm, bool> IsHeroLicenseExpandedProperty =
        AvaloniaProperty.RegisterDirect<ModInstallConfirmForm, bool>(
            nameof(IsHeroLicenseExpanded),
            owner => owner.IsHeroLicenseExpanded);

    /// <summary>
    /// Defines the <see cref="IsDependencyLicenseExpanded"/> direct property.
    /// </summary>
    public static readonly DirectProperty<ModInstallConfirmForm, bool> IsDependencyLicenseExpandedProperty =
        AvaloniaProperty.RegisterDirect<ModInstallConfirmForm, bool>(
            nameof(IsDependencyLicenseExpanded),
            owner => owner.IsDependencyLicenseExpanded);

    /// <summary>
    /// Gets the planned hero package, dependency changes, and pending license summaries.
    /// </summary>
    public ModPageViewModel.ModInstallPlanPreview Preview { get; }

    /// <summary>
    /// Gets the context-sensitive dialog title matching the planned operation kind.
    /// </summary>
    public string TitleText { get; }

    /// <summary>
    /// Gets the primary dialog confirmation label mirroring the planned operation verb in <see cref="TitleText"/>.
    /// </summary>
    public string PrimaryButtonText { get; }

    /// <summary>
    /// Gets the loaded inline license text shown inside the currently expanded license reader.
    /// </summary>
    public string? LicenseViewerText
    {
        get;
        private set => SetAndRaise(LicenseViewerTextProperty, ref field, value);
    }

    /// <summary>
    /// Gets the currently expanded license entry, or <see langword="null"/> when collapsed.
    /// </summary>
    public ModPageViewModel.ModInstallLicenseEntry? ExpandedLicense
    {
        get;
        private set => SetAndRaise(ExpandedLicenseProperty, ref field, value);
    }

    /// <summary>
    /// Gets whether the hero package's inline license reader is expanded inside the changes card.
    /// </summary>
    public bool IsHeroLicenseExpanded
    {
        get;
        private set => SetAndRaise(IsHeroLicenseExpandedProperty, ref field, value);
    }

    /// <summary>
    /// Gets whether a dependency's inline license reader is expanded inside the dependencies card.
    /// </summary>
    public bool IsDependencyLicenseExpanded
    {
        get;
        private set => SetAndRaise(IsDependencyLicenseExpandedProperty, ref field, value);
    }

    private readonly IModManager _modManager;

    /// <summary>
    /// Initializes a new <see cref="ModInstallConfirmForm"/> for <paramref name="preview"/>.
    /// </summary>
    public ModInstallConfirmForm(ModPageViewModel.ModInstallPlanPreview preview, IModManager modManager)
    {
        Preview = preview;
        _modManager = modManager;
        TitleText = preview.HeroPackage is null
            ? LocaleKey.ModPage_ConfirmInstall_DialogTitle.I18N()
            : preview.Kind switch
            {
                ModPageViewModel.ModInstallPlanKind.Update => LocaleKey.ModPage_ConfirmInstall_Title_Update.I18N(),
                ModPageViewModel.ModInstallPlanKind.Downgrade => LocaleKey.ModPage_ConfirmInstall_Title_Downgrade.I18N(),
                ModPageViewModel.ModInstallPlanKind.SwitchSource => LocaleKey.ModPage_ConfirmInstall_Title_SwitchSource.I18N(),
                _ => LocaleKey.ModPage_ConfirmInstall_Title_Install.I18N()
            };
        PrimaryButtonText = !preview.HasPackages
            ? LocaleKey.Common_Yes.I18N()
            : preview.Kind switch
            {
                ModPageViewModel.ModInstallPlanKind.Update => LocaleKey.ModPage_ConfirmInstall_UpdateButton.I18N(),
                ModPageViewModel.ModInstallPlanKind.Downgrade => LocaleKey.ModPage_ConfirmInstall_DowngradeButton.I18N(),
                ModPageViewModel.ModInstallPlanKind.SwitchSource => LocaleKey.ModPage_ConfirmInstall_SwitchSourceButton.I18N(),
                _ => LocaleKey.ModPage_InstallButton_Content.I18N()
            };

        InitializeComponent();
    }

    /// <summary>
    /// Builds accepted license timestamps for all pending licenses in <see cref="Preview"/>.
    /// </summary>
    public IReadOnlyDictionary<string, ModAcceptedLicense> BuildAcceptedLicenses()
    {
        var acceptedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var accepted = new Dictionary<string, ModAcceptedLicense>(StringComparer.Ordinal);
        foreach (var entry in Preview.PendingLicenses)
        {
            accepted[entry.ModId] = new ModAcceptedLicense
            {
                Spdx = entry.Spdx,
                AcceptedAtUnixSeconds = acceptedAt
            };
        }

        return accepted;
    }

    private void SetExpandedLicense(ModPageViewModel.ModInstallLicenseEntry? entry)
    {
        ExpandedLicense = entry;
        var isHero = entry is not null && string.Equals(entry.ModId, Preview.HeroPackage?.Id, StringComparison.Ordinal);
        IsHeroLicenseExpanded = isHero;
        IsDependencyLicenseExpanded = entry is not null && !isHero;
    }

    [RelayCommand]
    private async Task ToggleLicenseAsync(ModPageViewModel.ModInstallLicenseEntry? entry, CancellationToken cancellationToken)
    {
        if (entry is not { DocumentReference: { Length: > 0 } docRef }) return;

        if (Equals(entry, ExpandedLicense))
        {
            SetExpandedLicense(null);
            return;
        }

        try
        {
            var text = Preview.DocumentReader is { } reader
                ? await reader(docRef, cancellationToken)
                : await _modManager.ReadDocumentAsync(entry.SourceId, docRef, cancellationToken);
            LicenseViewerText = string.IsNullOrWhiteSpace(text)
                ? LocaleKey.ModPage_LicenseDialog_Empty.I18N()
                : text;
            SetExpandedLicense(entry);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LicenseViewerText = exception.Message;
            SetExpandedLicense(entry);
        }
    }
}
