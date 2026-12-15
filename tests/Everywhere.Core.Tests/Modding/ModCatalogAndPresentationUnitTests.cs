using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Hosting.Resolution;
using Everywhere.Modding.Packaging;
using Everywhere.ViewModels;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Standalone unit tests verifying that <see cref="ModHostCompatibility"/>, <see cref="ModCatalogView"/>,
/// <see cref="ModItemPresentation"/>, <see cref="ModDiscoverState"/>, and <see cref="ModOperationPreviewBuilder"/>
/// operate independently without instantiating <see cref="ModPageViewModel"/> or Avalonia windows.
/// </summary>
public sealed class ModCatalogAndPresentationUnitTests
{
    [Test]
    public void ModCatalogView_MultiSourceAndHostCompatibility_SelectsPrimaryAndDetectsUpdatesWithoutViewModel()
    {
        var host = new ModHostEnvironment(
            HostVersion: "1.0.0",
            ModApiVersion: "1.2.0",
            HostFramework: "net11.0",
            RuntimeIdentifier: "win-x64");

        var officialSource = new ModSourceInfo
        {
            Id = ModManager.OfficialSourceId,
            Url = "https://official.example.com/index.json",
            IsEnabled = true,
            IsSignatureRequired = true
        };
        var customSource = new ModSourceInfo
        {
            Id = "custom.feed",
            Url = "https://custom.example.com/index.json",
            IsEnabled = true
        };

        var officialIndex = CreateCatalogIndex(
            officialSource.Id,
            "Everywhere Official",
            ("acme.shared", "1.1.0", "[1.0.0,2.0.0)"),
            ("acme.sideloaded", "2.0.0", "[1.0.0,2.0.0)"));
        var customIndex = CreateCatalogIndex(
            customSource.Id,
            "Custom Feed",
            ("acme.shared", "1.4.0+build42", "[1.0.0,2.0.0)"),
            ("acme.future", "3.0.0", "[9.0.0,10.0.0)"));

        var catalogView = new ModCatalogView(
            [
                new ModSourceCatalogSnapshot(officialSource, officialIndex, Error: null),
                new ModSourceCatalogSnapshot(customSource, customIndex, Error: null)
            ],
            [officialSource, customSource],
            host);

        var installedFromCustom = new ModSummary
        {
            Id = "acme.shared",
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Shared" },
            Version = "1.2.0+old",
            SourceId = customSource.Id,
            IsEnabled = true,
            State = ModState.Active
        };
        var installedLocalZip = new ModSummary
        {
            Id = "acme.sideloaded",
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Sideloaded" },
            Version = "1.0.0",
            SourceId = ModStateRecord.LocalZipSourceId,
            IsEnabled = true,
            State = ModState.Active
        };

        var sharedCatalogs = catalogView.GetAvailableCatalogs("acme.shared");
        var primaryShared = ModCatalogView.SelectPrimaryCatalog(installedFromCustom, sharedCatalogs);
        var sharedUpdate = catalogView.ResolveAvailableUpdateVersion(installedFromCustom, primaryShared);

        var sideloadedPrimary = ModCatalogView.SelectPrimaryCatalog(
            installedLocalZip,
            catalogView.GetAvailableCatalogs("acme.sideloaded"));
        var sideloadedUpdate = catalogView.ResolveAvailableUpdateVersion(installedLocalZip, sideloadedPrimary);

        var incompatibleCatalog = catalogView.GetAvailableCatalogs("acme.future").Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ModHostCompatibility.AreVersionsEquivalent("1.4.0+build42", "1.4.0"), Is.True);
            Assert.That(sharedCatalogs, Has.Count.EqualTo(2));
            Assert.That(primaryShared?.Source.Id, Is.EqualTo(customSource.Id));
            Assert.That(sharedUpdate, Is.EqualTo("1.4.0+build42"));
            Assert.That(sideloadedUpdate, Is.Null);
            Assert.That(incompatibleCatalog.CompatibleVersion, Is.Null);
            Assert.That(incompatibleCatalog.IncompatibilityReason, Is.Not.Null);
            Assert.That(catalogView.IsSourceSigned(officialSource.Id), Is.True);
            Assert.That(catalogView.IsSourceSigned(customSource.Id), Is.False);
            Assert.That(catalogView.CreateSourceNameKey(customSource.Id).ToString(), Is.EqualTo("Custom Feed"));
        }
    }

    [Test]
    public void ModItemPresentation_OwnerFreeLifecycle_ExposesLocalZipAdoptionTargetSourceIdAndPreviewSwitching()
    {
        var sourceA = new ModSourceInfo { Id = ModManager.OfficialSourceId, Url = "https://a.example.com/index.json", IsEnabled = true };
        var sourceB = new ModSourceInfo { Id = "custom.feed", Url = "https://b.example.com/index.json", IsEnabled = true };

        var catalogView = new ModCatalogView(
            [
                new ModSourceCatalogSnapshot(sourceA, CreateCatalogIndex(sourceA.Id, "Source A", ("acme.mod", "1.0.0", "[1.0.0,2.0.0)")), Error: null),
                new ModSourceCatalogSnapshot(sourceB, CreateCatalogIndex(sourceB.Id, "Source B", ("acme.mod", "1.5.0", "[1.0.0,2.0.0)")), Error: null)
            ],
            [sourceA, sourceB],
            host: null);

        var available = catalogView.GetAvailableCatalogs("acme.mod");

        // 1. Uninstalled preview source switching preserves ModItemPresentation identity without ViewModel.
        var previewItem = new ModItemPresentation("acme.mod");
        previewItem.Update(
            installed: null,
            catalog: available[0],
            availableCatalogs: available,
            configuredSource: sourceA,
            availableUpdateVersion: null,
            catalogView: catalogView,
            hasSettings: false,
            isHostMutationBlocked: false);

        Assert.That(previewItem.SourceId, Is.EqualTo(sourceA.Id));
        Assert.That(previewItem.CanInstall, Is.True);

        var isSwitched = previewItem.SelectPreviewCatalog(sourceB.Id, catalogView);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(isSwitched, Is.True);
            Assert.That(previewItem.SourceId, Is.EqualTo(sourceB.Id));
            Assert.That(previewItem.Version, Is.EqualTo("1.5.0"));
        }

        previewItem.SetHostMutationBlocked(true);
        Assert.That(previewItem.CanInstall, Is.False);

        // 2. Installed LocalZip item exposes data-only TargetSourceId on its adoption notice.
        var localInstalled = new ModSummary
        {
            Id = "acme.mod",
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Acme Mod" },
            Version = "1.2.0",
            SourceId = ModStateRecord.LocalZipSourceId,
            IsEnabled = true,
            State = ModState.Active
        };
        var installedItem = new ModItemPresentation("acme.mod");
        installedItem.Update(
            installed: localInstalled,
            catalog: ModCatalogView.SelectPrimaryCatalog(localInstalled, available),
            availableCatalogs: available,
            configuredSource: null,
            availableUpdateVersion: null,
            catalogView: catalogView,
            hasSettings: false,
            isHostMutationBlocked: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(installedItem.Notices, Has.Count.EqualTo(1));
            Assert.That(installedItem.Notices[0].IsInfo, Is.True);
            Assert.That(installedItem.Notices[0].TargetSourceId, Is.EqualTo(sourceB.Id));
            Assert.That(installedItem.Notices[0].HasAction, Is.True);
        }
    }

    [Test]
    public void ModOperationPreviewBuilder_BuildInstallPlanPreview_SeparatesHeroFromDownloadedAndDisabledDependencies()
    {
        var officialSource = new ModSourceInfo
        {
            Id = ModManager.OfficialSourceId,
            Url = "https://official.example.com/index.json",
            IsEnabled = true,
            IsSignatureRequired = true
        };
        var catalogView = new ModCatalogView([], [officialSource], host: null);

        var disabledDepItem = new ModItemPresentation("acme.disabled-dep");
        disabledDepItem.Update(
            installed: new ModSummary
            {
                Id = "acme.disabled-dep",
                Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Disabled Dep" },
                Version = "1.0.0+abc",
                SourceId = officialSource.Id,
                IsEnabled = false,
                State = ModState.Inactive
            },
            catalog: null,
            availableCatalogs: [],
            configuredSource: officialSource,
            availableUpdateVersion: null,
            catalogView: catalogView,
            hasSettings: false,
            isHostMutationBlocked: false);

        var targetItem = new ModItemPresentation("acme.target");
        targetItem.Update(
            installed: new ModSummary
            {
                Id = "acme.target",
                Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Target Mod" },
                Version = "1.0.0",
                SourceId = officialSource.Id,
                IsEnabled = true,
                State = ModState.Active
            },
            catalog: null,
            availableCatalogs: [],
            configuredSource: officialSource,
            availableUpdateVersion: "2.0.0",
            catalogView: catalogView,
            hasSettings: false,
            isHostMutationBlocked: false);

        var itemsById = new Dictionary<string, ModItemPresentation>(StringComparer.Ordinal)
        {
            [disabledDepItem.Id] = disabledDepItem,
            [targetItem.Id] = targetItem
        };

        var dummyEntry = new UniversalModEntry
        {
            Assembly = "Test.dll",
            Type = "Test.Entry",
            Assemblies = ["Test.dll"],
            Framework = "net11.0",
            ModApiVersion = "[1.0.0,2.0.0)"
        };

        // Put dependency BEFORE target in SolveResult.Packages to ensure targetModId is still selected as HeroPackage.
        var plan = new ModOperationResult
        {
            Status = ModOperationStatus.ConfirmationRequired,
            AffectedDependencies = ["acme.disabled-dep"],
            SolveResult = new ModSolveResult
            {
                IsSuccess = true,
                Packages =
                [
                    new ResolvedModPackage
                    {
                        Id = "acme.new-dep",
                        Version = "1.1.0",
                        SourceId = officialSource.Id,
                        Intent = ModInstallIntent.AutoDependency,
                        SelectedEntry = dummyEntry,
                        IsAlreadyInstalledVersion = false
                    },
                    new ResolvedModPackage
                    {
                        Id = "acme.target",
                        Version = "2.0.0",
                        SourceId = officialSource.Id,
                        Intent = ModInstallIntent.Explicit,
                        SelectedEntry = dummyEntry,
                        IsAlreadyInstalledVersion = false
                    }
                ]
            }
        };

        var preview = ModOperationPreviewBuilder.BuildInstallPlanPreview(
            plan,
            targetModId: "acme.target",
            catalogView,
            itemsById);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(preview.HeroPackage?.Id, Is.EqualTo("acme.target"));
            Assert.That(preview.Kind, Is.EqualTo(ModInstallPlanKind.Update));
            Assert.That(preview.Dependencies.Select(static d => (d.Id, d.Action)),
                Is.EqualTo(
                    new[]
                    {
                        ("acme.new-dep", ModInstallDependencyAction.Install),
                        ("acme.disabled-dep", ModInstallDependencyAction.Enable)
                    }));
        }
    }

    [Test]
    public void ModDiscoverState_SearchFilterAndSort_UpdatesSectionsIndependentlyOfViewModel()
    {
        var sourceA = new ModSourceInfo { Id = "source.a", Url = "https://a.example.com/index.json", IsEnabled = true };
        var sourceB = new ModSourceInfo { Id = "source.b", Url = "https://b.example.com/index.json", IsEnabled = true };

        var indexA = CreateCatalogIndex(
            sourceA.Id,
            "Source A",
            ("acme.alpha", "1.0.0", "[1.0.0,2.0.0)"),
            ("acme.beta", "1.0.0", "[1.0.0,2.0.0)"));
        indexA.Mods[0].Metadata.SortValues["downloads"] = 50;
        indexA.Mods[1].Metadata.SortValues["downloads"] = 500;
        indexA.Metadata.SortKeys["downloads"] = new ModIndexSortKeyDeclaration
        {
            Order = "desc",
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Downloads" }
        };

        var indexB = CreateCatalogIndex(sourceB.Id, "Source B", ("acme.gamma", "1.0.0", "[1.0.0,2.0.0)"));

        var catalogView = new ModCatalogView(
            [
                new ModSourceCatalogSnapshot(sourceA, indexA, Error: null),
                new ModSourceCatalogSnapshot(sourceB, indexB, Error: null)
            ],
            [sourceA, sourceB],
            host: null);

        var items = catalogView.CatalogModIds
            .Select(id =>
            {
                var item = new ModItemPresentation(id);
                var avail = catalogView.GetAvailableCatalogs(id);
                item.Update(
                    installed: null,
                    catalog: avail[0],
                    availableCatalogs: avail,
                    configuredSource: avail[0].Source,
                    availableUpdateVersion: null,
                    catalogView: catalogView,
                    hasSettings: false,
                    isHostMutationBlocked: false);
                return item;
            })
            .ToArray();

        var discover = new ModDiscoverState();
        discover.Refresh(catalogView, items);

        Assert.That(discover.HasMultipleSources, Is.True);
        Assert.That(discover.CategorySections.Single().Items.Select(static i => i.Id),
            Is.EqualTo(new[] { "acme.alpha", "acme.beta", "acme.gamma" }));

        var downloadsSort = discover.SortOptionItems.Single(static s => s.Key == "downloads");
        discover.SelectSortOptionCommand.Execute(downloadsSort);
        Assert.That(discover.CategorySections.Single().Items.First().Id, Is.EqualTo("acme.beta"));
        Assert.That(discover.ActiveFilterChips, Has.Count.EqualTo(1));

        discover.SearchText = "non-existent-query";
        Assert.That(discover.IsNoSearchResults, Is.True);

        discover.ResetSearchAndFilters();
        Assert.That(discover.IsNoSearchResults, Is.False);
        Assert.That(discover.ActiveFilterChips, Is.Empty);
    }

    private static ModIndex CreateCatalogIndex(
        string sourceId,
        string title,
        params (string Id, string Version, string ApiRange)[] mods)
    {
        return new ModIndex
        {
            Format = 2,
            Id = sourceId,
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = title },
            Metadata = new ModIndexMetadata
            {
                Categories = new Dictionary<string, ModIndexDeclaration>(StringComparer.Ordinal)
                {
                    ["tools"] = new()
                    {
                        Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Tools" }
                    }
                }
            },
            Mods = mods
                .Select(m => new ModIndexEntry
                {
                    Id = m.Id,
                    Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = m.Id },
                    Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Test mod." },
                    Metadata = new ModIndexItemMetadata { Category = "tools" },
                    Channels = new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = m.Version },
                    Versions =
                    [
                        new ModIndexVersion
                        {
                            Version = m.Version,
                            Artifact = new ModArtifact
                            {
                                Url = $"https://example.com/{m.Id}-{m.Version}.zip",
                                Size = 1024,
                                Sha256 = "0123456789abcdef"
                            },
                            Entry = new UniversalModEntry
                            {
                                Assembly = "Test.dll",
                                Type = "Test.Entry",
                                Assemblies = ["Test.dll"],
                                Framework = "net11.0",
                                ModApiVersion = m.ApiRange
                            }
                        }
                    ]
                })
                .ToArray()
        };
    }
}
