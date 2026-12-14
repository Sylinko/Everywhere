using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Everywhere.Configuration;
using Everywhere.Core.I18N;
using Everywhere.I18N;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Testing;
using Everywhere.Navigation;
using Everywhere.ProcessIsolation.ModDevHost;
using Everywhere.ProcessIsolation.Rpc;
using Everywhere.ViewModels;
using NSubstitute;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Regression suite for R9 verifying that persistent mod diagnostics and RPC outcomes carry
/// language-reactive <see cref="IDynamicLocaleKey"/> summaries separated from raw English technical details.
/// </summary>
[NonParallelizable]
public sealed class ModDiagnosticLocalizationTests
{
    [Test]
    public async Task ModNoticeItem_WhenLocaleSwitches_UpdatesTitleAndSummaryDynamicallyAndPreservesTechnicalDetails()
    {
        var mockModManager = Substitute.For<IModManager>();
        var diagnostics = new ModDiagnostic[]
        {
            new()
            {
                ModId = "acme.app",
                Code = "MissingDependency",
                Detail = "Requires 'acme.dep' matching '[2.0.0,3.0.0)', found v1.0.0.\nSecond line raw stack note.",
                Arguments = ["acme.dep", "[2.0.0,3.0.0)", "1.0.0"]
            },
            new()
            {
                ModId = "acme.app",
                Code = "LocalDirectoryMissing",
                Detail = "Tracked development directory 'C:\\mods\\demo' was not found; keeping last cached package.",
                Arguments = [@"C:\mods\demo"]
            },
            new()
            {
                ModId = "acme.app",
                Code = "LocalImportFailed",
                Detail = "demo.zip: Manifest validation failed.",
                Arguments = ["demo.zip"]
            },
            new()
            {
                ModId = "acme.creator",
                Code = "SelfRetirementBlocked",
                Detail = "Cannot retire active mod(s) [acme.creator] from within an active call into those mod(s).",
                Arguments = ["acme.creator"]
            },
            new()
            {
                ModId = "acme.app",
                Code = "WeirdCustomFailure",
                Detail = "Raw technical detail line 1\nRaw technical detail line 2"
            },
            new()
            {
                ModId = "acme.app",
                Code = "DependencyDisabled",
                Detail = "Mod 'acme.app' requires disabled dependency 'acme.disabled.dep'.",
                Arguments = ["acme.disabled.dep"]
            }
        };

        var installedSummary = new ModSummary
        {
            Id = "acme.app",
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Acme App" },
            Version = "1.0.0",
            SourceId = ModStateRecord.LocalDirectorySourceId,
            IsEnabled = true,
            State = ModState.Failed,
            Diagnostics = diagnostics
        };

        mockModManager.LaunchMode.Returns(ModLaunchMode.Normal);
        mockModManager.SafeModeReason.Returns(ModSafeModeReason.None);
        mockModManager.QuarantinedModIds.Returns([]);
        mockModManager.RestartDiagnostics.Returns([]);
        mockModManager.StartupDiagnostics.Returns([]);
        mockModManager.Sources.Returns([]);
        mockModManager.InstalledMods.Returns([installedSummary]);

        await ModTestHost.RunAsync(
            async host =>
            {
                var previousLocale = LocaleManager.CurrentLocale;
                LocaleManager.CurrentLocale = LocaleName.En;
                await host.DrainUIAsync();

                using var viewModel = new ModPageViewModel(
                    mockModManager,
                    Substitute.For<IModSettingsRegistry>(),
                    new PersistentState(new InMemoryKeyValueStorage()) { HasShownModdingIntroduction = true },
                    Substitute.For<INavigationService>());
                await host.DrainUIAsync();

                var item = viewModel.InstalledSection.Items.Single();
                viewModel.ActiveDetailMod = item;
                Assert.That(viewModel.ActiveDetailMod, Is.Not.Null);
                Assert.That(viewModel.ActiveDetailMod!.Notices, Has.Count.EqualTo(6));

                var noticesControl = new ItemsControl
                {
                    DataContext = viewModel.ActiveDetailMod,
                    [!ItemsControl.ItemsSourceProperty] = new Binding(nameof(ModPageViewModel.ModItemPresentation.Notices)),
                    ItemTemplate = new FuncDataTemplate<ModPageViewModel.ModNoticeItem>((_, _) =>
                    {
                        var title = new TextBlock { Name = "NoticeTitle", [!TextBlock.TextProperty] = new Binding("TitleKey^") };
                        var summary = new TextBlock { Name = "NoticeSummary", [!TextBlock.TextProperty] = new Binding("SummaryKey^") };
                        var technicalText = new SelectableTextBlock
                        {
                            Name = "NoticeTechnicalDetail",
                            [!TextBlock.TextProperty] = new Binding(nameof(ModPageViewModel.ModNoticeItem.TechnicalDetail))
                        };
                        var expander = new Expander
                        {
                            Name = "NoticeTechnicalExpander",
                            [!Visual.IsVisibleProperty] = new Binding(nameof(ModPageViewModel.ModNoticeItem.TechnicalDetail))
                            {
                                Converter = Avalonia.Data.Converters.StringConverters.IsNotNullOrEmpty
                            },
                            Content = technicalText
                        };
                        return new StackPanel { Children = { title, summary, expander } };
                    })
                };

                var window = new Window { Width = 640, Height = 480, Content = noticesControl };
                window.Show();
                try
                {
                    await host.DrainUIAsync();
                    window.UpdateLayout();

                    var expanders = noticesControl.GetVisualDescendants()
                        .OfType<Expander>()
                        .Where(static e => e.Name == "NoticeTechnicalExpander")
                        .ToArray();

                    Assert.That(expanders, Has.Length.EqualTo(6));
                    foreach (var expander in expanders)
                    {
                        expander.IsExpanded = true;
                    }

                    await host.DrainUIAsync();
                    window.UpdateLayout();

                    var titlesEn = GetVisualText(noticesControl, "NoticeTitle");
                    var summariesEn = GetVisualText(noticesControl, "NoticeSummary");
                    var technicalsEn = GetVisualText(noticesControl, "NoticeTechnicalDetail");

                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(expanders.All(static e => e.IsVisible), Is.True);
                        Assert.That(titlesEn[0], Is.EqualTo("Required dependency unavailable"));
                        Assert.That(summariesEn[0], Does.Contain("acme.dep").And.Contain("[2.0.0,3.0.0)"));
                        Assert.That(summariesEn[1], Does.Contain(@"C:\mods\demo"));
                        Assert.That(summariesEn[2], Does.Contain("demo.zip"));
                        Assert.That(summariesEn[3], Does.Contain("acme.creator"));
                        Assert.That(titlesEn[4], Is.EqualTo("Mod issue (WeirdCustomFailure)"));
                        Assert.That(summariesEn[4], Is.EqualTo("Inspect technical details for diagnostic information."));
                        Assert.That(titlesEn[5], Is.EqualTo("Required dependency unavailable"));
                        Assert.That(summariesEn[5], Does.Contain("acme.disabled.dep").And.Contain("disabled"));
                        Assert.That(technicalsEn, Has.Length.EqualTo(6));
                        Assert.That(technicalsEn[4], Does.Contain("Raw technical detail line 1").And.Contain("Raw technical detail line 2"));
                    }

                    // Switch UI locale dynamically without rebuilding ViewModel or Notice items.
                    LocaleManager.CurrentLocale = LocaleName.ZhHans;
                    await host.DrainUIAsync();
                    window.UpdateLayout();

                    var titlesZh = GetVisualText(noticesControl, "NoticeTitle");
                    var summariesZh = GetVisualText(noticesControl, "NoticeSummary");
                    var technicalsZh = GetVisualText(noticesControl, "NoticeTechnicalDetail");

                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(titlesZh[0], Is.EqualTo("所需依赖模组不可用"));
                        Assert.That(summariesZh[0], Does.Contain("acme.dep").And.Contain("[2.0.0,3.0.0)").And.Not.EqualTo(summariesEn[0]));
                        Assert.That(summariesZh[1], Does.Contain(@"C:\mods\demo").And.Not.EqualTo(summariesEn[1]));
                        Assert.That(summariesZh[2], Does.Contain("demo.zip").And.Not.EqualTo(summariesEn[2]));
                        Assert.That(summariesZh[3], Does.Contain("acme.creator").And.Not.EqualTo(summariesEn[3]));
                        Assert.That(titlesZh[4], Is.EqualTo("模组运行异常（WeirdCustomFailure）"));
                        Assert.That(summariesZh[4], Is.EqualTo("请展开技术详情以查看诊断信息。"));
                        Assert.That(titlesZh[5], Is.EqualTo("所需依赖模组不可用"));
                        Assert.That(summariesZh[5], Does.Contain("acme.disabled.dep").And.Contain("禁用").And.Not.EqualTo(summariesEn[5]));
                        // Separate technical detail stays intact across UI language changes.
                        Assert.That(technicalsZh, Is.EqualTo(technicalsEn));
                    }
                }
                finally
                {
                    LocaleManager.CurrentLocale = previousLocale;
                    window.Content = null;
                    window.Close();
                }
            },
            new ModTestHostOptions
            {
                ShouldAutoLoadStagedMods = false,
                IsOnlyDevMods = true
            });
    }

    [AvaloniaTest]
    public void ModDiagnosticFormatter_WhenDetailNewlinesChange_DoesNotAlterUserSummary()
    {
        var previousLocale = LocaleManager.CurrentLocale;
        try
        {
            var singleLine = new ModDiagnostic
            {
                ModId = "acme.dep",
                Code = "DependencyFailed",
                Detail = "Selected dependencies are not active: acme.core.",
                Arguments = ["acme.core"]
            };
            var multiLine = singleLine with
            {
                Detail = "\nCustom heading line that would have leaked\nSelected dependencies are not active: acme.core."
            };

            var formattedSingle = ModDiagnosticFormatter.Format(singleLine);
            var formattedMulti = ModDiagnosticFormatter.Format(multiLine);

            LocaleManager.CurrentLocale = LocaleName.En;
            Assert.That(formattedSingle.SummaryKey.ToString(), Is.EqualTo(formattedMulti.SummaryKey.ToString()));
            Assert.That(formattedSingle.SummaryKey.ToString(), Does.Not.Contain("Custom heading line"));

            LocaleManager.CurrentLocale = LocaleName.ZhHans;
            Assert.That(formattedSingle.SummaryKey.ToString(), Is.EqualTo(formattedMulti.SummaryKey.ToString()));
            Assert.That(formattedMulti.SummaryKey.ToString(), Does.Contain("acme.core"));
            Assert.That(formattedMulti.TechnicalDetail, Does.Contain("Custom heading line"));
        }
        finally
        {
            LocaleManager.CurrentLocale = previousLocale;
        }
    }

    [AvaloniaTest]
    public void DevHostModOperationResponse_MessagePackRoundTrip_PreservesDynamicLocaleKeyAcrossLocaleSwitch()
    {
        var previousLocale = LocaleManager.CurrentLocale;
        try
        {
            var codec = new MessagePackRpcPayloadCodec();
            var response = new DevHostModOperationResponse
            {
                IsSuccess = false,
                Status = nameof(ModOperationStatus.Failed),
                Message = "Cannot retire active mod(s) [acme.creator] from within an active call into those mod(s).",
                Diagnostics = ["acme.creator: SelfRetirementBlocked: blocked"],
                MessageKey = ModDiagnosticFormatter.CreateSelfRetirementBlockedMessageKey(["acme.creator"])
            };

            var payload = codec.Serialize(response);
            var roundTripped = codec.Deserialize<DevHostModOperationResponse>(payload);

            Assert.That(roundTripped.MessageKey, Is.Not.Null);

            LocaleManager.CurrentLocale = LocaleName.En;
            var enText = roundTripped.MessageKey!.ToString();

            LocaleManager.CurrentLocale = LocaleName.ZhHans;
            var zhText = roundTripped.MessageKey.ToString();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(enText, Does.Contain("acme.creator").And.Contain("active mod"));
                Assert.That(zhText, Does.Contain("acme.creator").And.Not.EqualTo(enText));
                Assert.That(roundTripped.Diagnostics, Is.EqualTo(response.Diagnostics));
            }
        }
        finally
        {
            LocaleManager.CurrentLocale = previousLocale;
        }
    }

    [AvaloniaTest]
    public void ModNoticeItem_StartupBinaryIncompatibilityAndConsolidatedCleanup_PresentsFriendlyDiagnosticsAndRecoveryControls()
    {
        var mockModManager = Substitute.For<IModManager>();
        var diagnostics = new ModDiagnostic[]
        {
            new()
            {
                ModId = "acme.oauth",
                Code = "ModBinaryIncompatible",
                Detail = "System.TypeLoadException: Could not load type 'Everywhere.AI.IModelProviderRegistry' from assembly 'Everywhere.Core'."
            },
            new()
            {
                ModId = "acme.oauth",
                Code = "ModInitializeCleanupFailed",
                Detail = "System.TypeLoadException: Could not load type 'Everywhere.AI.IModelProviderExtension' from assembly 'Everywhere.Core'."
            }
        };

        var pendingKind = ModPendingRestartKind.None;
        ModPendingOperation? pendingOp = null;

        var isPersistenceBlocked = false;
        mockModManager.LaunchMode.Returns(ModLaunchMode.Normal);
        mockModManager.SafeModeReason.Returns(ModSafeModeReason.None);
        mockModManager.QuarantinedModIds.Returns([]);
        mockModManager.IsRestartRequired.Returns(true);
        mockModManager.IsPersistenceReconciliationRequired.Returns(_ => isPersistenceBlocked);
        mockModManager.RestartDiagnostics.Returns(diagnostics);
        mockModManager.StartupDiagnostics.Returns(diagnostics);
        mockModManager.Sources.Returns([]);
        mockModManager.InstalledMods.Returns(_ =>
        [
            new ModSummary
            {
                Id = "acme.oauth",
                Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Acme OAuth" },
                Version = "1.0.0",
                SourceId = ModStateRecord.LocalZipSourceId,
                IsEnabled = pendingKind != ModPendingRestartKind.Uninstall,
                State = ModState.Failed,
                PendingOperation = pendingOp,
                PendingRestartKind = pendingKind,
                Diagnostics = diagnostics
            }
        ]);

        using var viewModel = new ModPageViewModel(
            mockModManager,
            Substitute.For<IModSettingsRegistry>(),
            new PersistentState(new InMemoryKeyValueStorage()) { HasShownModdingIntroduction = true },
            Substitute.For<INavigationService>());
        Dispatcher.UIThread.RunJobs();

        var item = viewModel.InstalledSection.Items.Single();
        var snapshot = viewModel.CreateRestartDetailsSnapshot();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.IsRestartRequired, Is.True);
            Assert.That(viewModel.CanMutateMods, Is.True);
            Assert.That(item.CanToggleEnabled, Is.True);
            Assert.That(item.CanShowEnableSwitch, Is.True);
            Assert.That(item.CanUninstall, Is.True);
            Assert.That(item.HasCancellablePendingOperation, Is.False);
            Assert.That(
                viewModel.RestartRequiredTitleKey.ToString(),
                Is.EqualTo(LocaleKey.ModPage_RestartRequired_StartupFault_Title.I18N()));
            Assert.That(snapshot.HasPendingEntries, Is.False);
            Assert.That(
                snapshot.ExplanationKey.ToString(),
                Is.EqualTo(LocaleKey.ModPage_RestartRequired_StartupFault_Description.I18N()));
            Assert.That(item.StatusBadge?.TextKey.ToString(), Is.EqualTo(LocaleKey.ModPage_Status_Error.I18N()));
            Assert.That(item.Notices, Has.Count.EqualTo(1));
            Assert.That(
                item.Notices[0].TitleKey.ToString(),
                Is.EqualTo(LocaleKey.ModPage_Diagnostic_ModIncompatibleBinary.I18N()));
            Assert.That(
                item.Notices[0].SummaryKey.ToString(),
                Is.EqualTo(LocaleKey.ModPage_Diagnostic_ModIncompatibleBinary_Summary.I18N()));
            Assert.That(item.Notices[0].TechnicalDetail, Does.Contain("IModelProviderRegistry"));
            Assert.That(item.Notices[0].TechnicalDetail, Does.Contain("IModelProviderExtension"));
        }

        // Marking pending uninstall switches card badge to a clock and hides redundant actions.
        pendingKind = ModPendingRestartKind.Uninstall;
        pendingOp = new ModPendingOperation { Kind = ModPendingOperationKind.Uninstall, PreviousIsEnabled = true };
        mockModManager.StateChanged += Raise.Event<EventHandler>(mockModManager, EventArgs.Empty);
        Dispatcher.UIThread.RunJobs();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.IsPendingUninstall, Is.True);
            Assert.That(item.CanShowEnableSwitch, Is.False);
            Assert.That(item.CanToggleEnabled, Is.False);
            Assert.That(item.CanUninstall, Is.False);
            Assert.That(item.HasCancellablePendingOperation, Is.True);
            Assert.That(item.CanRestartToApply, Is.True);
            Assert.That(item.StatusBadge?.Kind, Is.EqualTo(ModPageViewModel.ModStatusBadgeKind.PendingRestart));
            Assert.That(item.StatusBadge?.TextKey.ToString(), Is.EqualTo(LocaleKey.ModPage_PendingRestart_Uninstall.I18N()));
            Assert.That(item.CornerBadge?.Kind, Is.EqualTo(ModPageViewModel.ModCornerBadgeKind.PendingRestart));
            Assert.That(item.CornerBadge?.Icon, Is.EqualTo(Tabler.Avalonia.TablerIconKind.Clock));
            Assert.That(
                item.CancelPendingOperationLabelKey?.ToString(),
                Is.EqualTo(LocaleKey.ModPage_CancelUninstallButton_Content.I18N()));
        }

        // Disk divergence blocks mutations cleanly.
        pendingKind = ModPendingRestartKind.None;
        pendingOp = null;
        isPersistenceBlocked = true;
        mockModManager.StateChanged += Raise.Event<EventHandler>(mockModManager, EventArgs.Empty);
        Dispatcher.UIThread.RunJobs();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.CanMutateMods, Is.False);
            Assert.That(item.CanToggleEnabled, Is.False);
            Assert.That(
                viewModel.RestartRequiredDescriptionKey.ToString(),
                Is.EqualTo(LocaleKey.ModPage_RestartRequired_PersistenceDescription.I18N()));
        }
    }

    private static string[] GetVisualText(Control root, string controlName) =>
        root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(tb => string.Equals(tb.Name, controlName, StringComparison.Ordinal))
            .Select(static tb => tb.Text ?? string.Empty)
            .ToArray();
}
