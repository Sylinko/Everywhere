using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Everywhere.AI;
using Everywhere.Cloud;
using Everywhere.Configuration;
using Everywhere.Configuration.Engine;
using Everywhere.Configuration.Migrations;
using Everywhere.Core.I18N;
using Everywhere.I18N;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Tabler.Avalonia;

namespace Everywhere.Core.Tests.AI;

public sealed class HybridAssistantSelectionTests
{
    [Test]
    public void Migration_20261129180000_ConvertsAutoSelectToPolymorphicHybridAssistant_AndPassesSettingsPatchBinder()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(
                tempFile,
                """
                {
                  "Version": "0.9.0-canary.20261124.30",
                  "SystemAssistant": {
                    "TitleGeneration": { "AutoSelect": true },
                    "ToolApproval": {
                      "AutoSelect": false,
                      "RequestTimeoutSeconds": 45,
                      "Configuration": { "$type": "advanced", "ModelId": "manual-approval-model" }
                    },
                    "DefaultSubagent": { "AutoSelect": true },
                    "ImageUnderstanding": {
                      "AutoSelect": false,
                      "Configuration": { "$type": "advanced", "ModelId": "manual-vision-model" }
                    }
                  }
                }
                """);

            var serviceProvider = Substitute.For<IServiceProvider>();
            using var migrationProvider = new ServiceCollection()
                .AddSettingsMigration<_20261129180000_0_9_1_canary_20261201_31>()
                .BuildServiceProvider();
            var migrator = new SettingsMigrator(
                tempFile,
                migrationProvider,
                Substitute.For<ILogger>(),
                root =>
                {
                    var binder = new SettingsPatchBinder();
                    binder.Patch(root, new Settings(serviceProvider));
                    Assert.That(
                        binder.Diagnostics.Where(static d => d.Severity >= SettingsEngineDiagnosticSeverity.Error),
                        Is.Empty);
                });

            migrator.Migrate();

            var migratedRoot = JsonNode.Parse(File.ReadAllText(tempFile))!.AsObject();
            var sys = migratedRoot["SystemAssistant"]!.AsObject();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sys["TitleGeneration"]!["$type"]!.GetValue<string>(), Is.EqualTo("auto"));
                Assert.That(sys["ToolApproval"]!["$type"]!.GetValue<string>(), Is.EqualTo("manual"));
                Assert.That(sys["Subagent"]!["$type"]!.GetValue<string>(), Is.EqualTo("auto"));
                Assert.That(sys.ContainsKey("DefaultSubagent"), Is.False);
                Assert.That(sys["ImageUnderstanding"]!["$type"]!.GetValue<string>(), Is.EqualTo("manual"));
                Assert.That(sys["TitleGeneration"]!.AsObject().ContainsKey("AutoSelect"), Is.False);
                Assert.That(sys["ToolApproval"]!.AsObject().ContainsKey("AutoSelect"), Is.False);
                Assert.That(
                    sys["ToolApproval"]![nameof(ManualHybridAssistant.Assistant)]!["RequestTimeoutSeconds"]!.GetValue<int>(),
                    Is.EqualTo(45));
            }

            var bound = new Settings(serviceProvider);
            new SettingsPatchBinder().Patch(migratedRoot, bound);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(bound.SystemAssistant.TitleGeneration, Is.TypeOf<AutoHybridAssistant>());
                Assert.That(bound.SystemAssistant.ToolApproval, Is.TypeOf<ManualHybridAssistant>());
                Assert.That(bound.SystemAssistant.Subagent, Is.TypeOf<AutoHybridAssistant>());
                Assert.That(bound.SystemAssistant.ImageUnderstanding, Is.TypeOf<ManualHybridAssistant>());

                var manualApproval = (ManualHybridAssistant)bound.SystemAssistant.ToolApproval;
                Assert.That(manualApproval.Assistant.RequestTimeoutSeconds, Is.EqualTo(45));
                Assert.That(manualApproval.Assistant.Configuration.ModelId, Is.EqualTo("manual-approval-model"));

                var manualVision = (ManualHybridAssistant)bound.SystemAssistant.ImageUnderstanding;
                Assert.That(manualVision.Assistant.Configuration.ModelId, Is.EqualTo("manual-vision-model"));
            }
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Test]
    public void Migration_20261129180000_WhenAutoSelectIsAbsent_DefaultsToAutoHybridAssistant()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(
                tempFile,
                """
                {
                  "Version": "0.9.0-canary.20261124.30",
                  "SystemAssistant": {
                    "TitleGeneration": {},
                    "ToolApproval": { "AutoSelect": false }
                  }
                }
                """);

            using var migrationProvider = new ServiceCollection()
                .AddSettingsMigration<_20261129180000_0_9_1_canary_20261201_31>()
                .BuildServiceProvider();
            var migrator = new SettingsMigrator(
                tempFile,
                migrationProvider,
                Substitute.For<ILogger>());

            migrator.Migrate();

            var sys = JsonNode.Parse(File.ReadAllText(tempFile))!["SystemAssistant"]!.AsObject();
            Assert.Multiple(() =>
            {
                Assert.That(sys["TitleGeneration"]!["$type"]!.GetValue<string>(), Is.EqualTo("auto"));
                Assert.That(sys["ToolApproval"]!["$type"]!.GetValue<string>(), Is.EqualTo("manual"));
            });
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Test]
    public void Resolver_ResolveDetailed_HandlesAllModesAndDanglingCustomAssistantFallback()
    {
        var provider = Substitute.For<IServiceProvider>();
        var settings = new Settings(provider);
        var catalog = new AssistantCatalog(
            Substitute.For<IPresetModelProvider>(),
            Substitute.For<IOfficialModelProvider>(),
            new Everywhere.Authentication.AuthenticationProviderRegistry());
        var resolver = new AssistantSpecializationResolver(catalog, settings);

        var current = new CustomAssistant
        {
            Name = "Current",
            Configuration = new AdvancedAssistantConfiguration { ModelId = "current-model" }
        };
        var referenced = new CustomAssistant
        {
            Name = "Referenced",
            Configuration = new AdvancedAssistantConfiguration { ModelId = "referenced-model" }
        };
        settings.Model.CustomAssistants.Add(current);
        settings.Model.CustomAssistants.Add(referenced);

        // Auto
        HybridAssistant slot = new AutoHybridAssistant();
        var autoResult = resolver.ResolveDetailed(slot, current);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(autoResult.Assistant, Is.SameAs(current));
            Assert.That(autoResult.IsExplicitlyConfigured, Is.False);
            Assert.That(autoResult.IsMissingCustomAssistant, Is.False);
        }

        // Manual
        var manualSlot = new ManualHybridAssistant();
        slot = manualSlot;
        var manualResult = resolver.ResolveDetailed(slot, current);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(manualResult.Assistant, Is.SameAs(manualSlot.Assistant));
            Assert.That(manualResult.IsExplicitlyConfigured, Is.True);
            Assert.That(manualResult.IsMissingCustomAssistant, Is.False);
        }

        // Valid CustomAssistant
        slot = new CustomHybridAssistant { AssistantId = referenced.Id };
        var customResult = resolver.ResolveDetailed(slot, current);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(customResult.Assistant, Is.SameAs(referenced));
            Assert.That(customResult.IsExplicitlyConfigured, Is.True);
            Assert.That(customResult.IsMissingCustomAssistant, Is.False);
        }

        // Dangling CustomAssistantId falls back to Auto
        slot = new CustomHybridAssistant { AssistantId = Guid.CreateVersion7() };
        var missingResult = resolver.ResolveDetailed(slot, current);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(missingResult.Assistant, Is.SameAs(current));
            Assert.That(missingResult.IsExplicitlyConfigured, Is.False);
            Assert.That(missingResult.IsMissingCustomAssistant, Is.True);
        }

        // TryResolveDetailed with null currentAssistant
        Assert.That(resolver.TryResolveDetailed(new AutoHybridAssistant(), currentAssistant: null), Is.Null);

        var nullManualResult = resolver.TryResolveDetailed(manualSlot, currentAssistant: null);
        Assert.That(nullManualResult?.Assistant, Is.SameAs(manualSlot.Assistant));

        var nullCustomResult = resolver.TryResolveDetailed(new CustomHybridAssistant { AssistantId = referenced.Id }, currentAssistant: null);
        Assert.That(nullCustomResult?.Assistant, Is.SameAs(referenced));

        Assert.That(resolver.TryResolveDetailed(new CustomHybridAssistant { AssistantId = Guid.CreateVersion7() }, currentAssistant: null), Is.Null);

        var titleSystemAssistant = new SystemAssistant(ModelSpecializations.TitleGeneration)
        {
            HybridAssistant = new CustomHybridAssistant { AssistantId = referenced.Id }
        };
        var systemResult = resolver.ResolveDetailed(titleSystemAssistant, current);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(systemResult.Assistant, Is.SameAs(referenced));
            Assert.That(systemResult.IsExplicitlyConfigured, Is.True);
            Assert.That(systemResult.IsMissingCustomAssistant, Is.False);
        }
    }

    [Test]
    public void SettingsExtensions_FindAndClearCustomAssistantReferences_AndOnlyTracksManualApiKeyUses()
    {
        var provider = Substitute.For<IServiceProvider>();
        var settings = new Settings(provider);

        var apiKeyId = Guid.CreateVersion7();
        var apiKey = new ApiKey { Id = apiKeyId, Name = "Test Key" };
        settings.Model.ApiKeys.Add(apiKey);

        var custom = new CustomAssistant
        {
            Name = "Helper",
            Configuration = new PresetAssistantConfiguration()
        };
        settings.Model.CustomAssistants.Add(custom);

        settings.SystemAssistant.TitleGeneration = new AutoHybridAssistant();
        settings.SystemAssistant.ToolApproval = new CustomHybridAssistant { AssistantId = custom.Id };
        settings.SystemAssistant.Subagent = new ManualHybridAssistant
        {
            Assistant = new Assistant
            {
                Configuration = new PresetAssistantConfiguration { Authentication = new ApiKeyAuthentication { ApiKeyId = apiKeyId } }
            }
        };
        settings.SystemAssistant.ImageUnderstanding = new CustomHybridAssistant { AssistantId = custom.Id };
        settings.TextSelection.Assistant = new CustomHybridAssistant { AssistantId = custom.Id };

        var apiKeyRefs = settings.FindApiKeyReferences(settings.Model.ApiKeys, apiKey);
        var systemRefs = settings.FindCustomAssistantSystemReferences(custom.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(apiKeyRefs.Select(static r => r.NameKey), Is.EqualTo(new[]
            {
                new DynamicLocaleKey(LocaleKey.SystemAssistantSettings_Subagent_Header)
            }));
            Assert.That(systemRefs, Is.EqualTo(new[]
            {
                new DynamicLocaleKey(LocaleKey.SystemAssistantSettings_ToolApproval_Header),
                new DynamicLocaleKey(LocaleKey.SystemAssistantSettings_ImageUnderstanding_Header),
                new DynamicLocaleKey(LocaleKey.TextSelectionSettings_Assistant_Header)
            }));
        }

        settings.ClearCustomAssistantSystemReferences(custom.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(settings.SystemAssistant.ToolApproval, Is.TypeOf<AutoHybridAssistant>());
            Assert.That(settings.SystemAssistant.ImageUnderstanding, Is.TypeOf<AutoHybridAssistant>());
            Assert.That(settings.TextSelection.Assistant, Is.TypeOf<AutoHybridAssistant>());
            Assert.That(settings.SystemAssistant.Subagent, Is.TypeOf<ManualHybridAssistant>());
        }

        settings.TextSelection.Assistant = new ManualHybridAssistant
        {
            Assistant = new Assistant
            {
                Configuration = new PresetAssistantConfiguration { Authentication = new ApiKeyAuthentication { ApiKeyId = apiKeyId } }
            }
        };
        Assert.That(
            settings.FindApiKeyReferences(settings.Model.ApiKeys, apiKey).Select(static r => r.NameKey),
            Is.EqualTo(new[]
            {
                new DynamicLocaleKey(LocaleKey.SystemAssistantSettings_Subagent_Header),
                new DynamicLocaleKey(LocaleKey.TextSelectionSettings_Assistant_Header)
            }));
    }

    [AvaloniaTest]
    public void HybridAssistantSelector_SwitchesPolymorphicModesRetainsManualDraftAndFlagsMissingAssistant()
    {
        var first = new CustomAssistant { Name = "First" };
        var second = new CustomAssistant { Name = "Second" };
        var assistants = new ObservableCollection<CustomAssistant>([first, second]);

        var selector = new HybridAssistantSelector
        {
            CustomAssistants = assistants,
            AutoModeIcon = TablerIconKind.Link,
            AutoModeLabelKey = new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_CurrentAssistant),
            HybridAssistant = new AutoHybridAssistant()
        };
        var window = new Window { Content = selector };
        window.Show();
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(selector.IsAutoMode, Is.True);
                Assert.That(selector.AutoModeIcon, Is.EqualTo(TablerIconKind.Link));
                Assert.That(selector.AutoModeLabelKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_CurrentAssistant)));
                Assert.That(selector.SelectedCustomAssistant, Is.Null);
                Assert.That(selector.IsCustomAssistantSelected, Is.False);
                Assert.That(selector.IsMissingCustomAssistant, Is.False);
                Assert.That(selector.HasCustomAssistants, Is.True);
                Assert.That(selector.ManualPreviewKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.HybridAssistant_Manual_NotConfigured)));
            }

            // Selecting a custom assistant switches to CustomHybridAssistant and uses Option A trigger format.
            selector.SelectCustomAssistantCommand.Execute(second);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(selector.HybridAssistant, Is.TypeOf<CustomHybridAssistant>());
                Assert.That(((CustomHybridAssistant)selector.HybridAssistant!).AssistantId, Is.EqualTo(second.Id));
                Assert.That(selector.SelectedCustomAssistant, Is.SameAs(second));
                Assert.That(selector.IsCustomAssistantSelected, Is.True);
                Assert.That(selector.IsMissingCustomAssistant, Is.False);
                Assert.That(selector.TriggerPrimaryKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_CustomAssistant)));
                Assert.That(selector.TriggerSecondaryKey, Is.EqualTo(new DirectLocaleKey("Second")));
            }

            // Removing the selected assistant flags IsMissingCustomAssistant.
            assistants.Remove(second);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(selector.SelectedCustomAssistant, Is.Null);
                Assert.That(selector.IsCustomAssistantSelected, Is.False);
                Assert.That(selector.IsMissingCustomAssistant, Is.True);
                Assert.That(selector.TriggerPrimaryKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.HybridAssistant_MissingCustomAssistant_Label)));
                Assert.That(selector.TriggerSecondaryKey, Is.Null);
            }

            // Selecting Auto creates an AutoHybridAssistant and clears missing warning.
            selector.SelectAutoCommand.Execute(null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(selector.HybridAssistant, Is.TypeOf<AutoHybridAssistant>());
                Assert.That(selector.IsAutoMode, Is.True);
                Assert.That(selector.IsMissingCustomAssistant, Is.False);
                Assert.That(selector.TriggerPrimaryKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_CurrentAssistant)));
            }

            // Configure a manual draft, switch to Auto, and switch back: UI retains the draft without leaking into Auto mode.
            selector.SelectManualAndConfigureCommand.Execute(null);
            var manual = (ManualHybridAssistant)selector.HybridAssistant!;
            manual.Assistant.Configuration = new AdvancedAssistantConfiguration { ModelId = "manual-model" };
            using (Assert.EnterMultipleScope())
            {
                Assert.That(selector.IsManualMode, Is.True);
                Assert.That(selector.TriggerPrimaryKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_Manual)));
                Assert.That(selector.TriggerSecondaryKey, Is.EqualTo(new DirectLocaleKey("manual-model")));
            }

            selector.SelectAutoCommand.Execute(null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(selector.HybridAssistant, Is.TypeOf<AutoHybridAssistant>());
                Assert.That(selector.ManualPreviewKey, Is.EqualTo(new DirectLocaleKey("manual-model")));
            }

            selector.SelectManualAndConfigureCommand.Execute(null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(selector.HybridAssistant, Is.SameAs(manual));
                Assert.That(selector.IsManualMode, Is.True);
                Assert.That(selector.TriggerSecondaryKey, Is.EqualTo(new DirectLocaleKey("manual-model")));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void SettingsControls_SystemAndTextSelection_ConfigureSelectorParametersAndBindTwoWay()
    {
        var provider = Substitute.For<IServiceProvider>();
        var settings = new Settings(provider);
        var targetAssistant = new CustomAssistant { Name = "Picked" };
        settings.Model.CustomAssistants.Add(targetAssistant);

        var systemControls = settings.SystemAssistant.SettingsItems
            .SelectMany(static item => item is SettingsGroupItem group ? group.Children ?? Enumerable.Empty<SettingsItem>() : [item])
            .OfType<SettingsControlItem>()
            .Select(item => (SystemAssistantSelector)item.CreateControl())
            .ToList();

        Assert.That(systemControls, Has.Count.EqualTo(4));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                systemControls.Select(static c => c.SystemAssistant.RequiredSpecializations),
                Is.EqualTo(new[]
                {
                    ModelSpecializations.TitleGeneration,
                    ModelSpecializations.Default,
                    ModelSpecializations.ImageUnderstanding,
                    ModelSpecializations.ToolApproval
                }));
            Assert.That(
                systemControls.Select(static c => c.AutoModeIcon),
                Is.EqualTo(new[]
                {
                    TablerIconKind.Wand,
                    TablerIconKind.Link,
                    TablerIconKind.Wand,
                    TablerIconKind.Link
                }));
            Assert.That(
                systemControls.Select(static c => c.AutoModeLabelKey),
                Is.EqualTo(new[]
                {
                    new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_Auto),
                    new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_CurrentAssistant),
                    new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_Auto),
                    new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_CurrentAssistant)
                }));
        }

        var toolApprovalSelector = systemControls.Single(static c => c.SystemAssistant.RequiredSpecializations == ModelSpecializations.ToolApproval);
        toolApprovalSelector.SelectCustomAssistantCommand.Execute(targetAssistant);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(settings.SystemAssistant.ToolApproval, Is.TypeOf<CustomHybridAssistant>());
            Assert.That(((CustomHybridAssistant)settings.SystemAssistant.ToolApproval).AssistantId, Is.EqualTo(targetAssistant.Id));
            Assert.That(settings.SystemAssistant.ToolApprovalAssistant.HybridAssistant, Is.SameAs(settings.SystemAssistant.ToolApproval));
        }

        settings.SystemAssistant.ToolApproval = new AutoHybridAssistant();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(toolApprovalSelector.HybridAssistant, Is.TypeOf<AutoHybridAssistant>());
            Assert.That(toolApprovalSelector.IsAutoMode, Is.True);
        }

        var selectionControl = settings.TextSelection.AssistantControl.CreateControl();
        var selectionSelector = (HybridAssistantSelector)selectionControl;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(selectionSelector, Is.Not.TypeOf<SystemAssistantSelector>());
            Assert.That(selectionSelector.AutoModeIcon, Is.EqualTo(TablerIconKind.Link));
            Assert.That(
                selectionSelector.AutoModeLabelKey,
                Is.EqualTo(new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_CurrentAssistant)));
        }

        selectionSelector.SelectCustomAssistantCommand.Execute(targetAssistant);
        Assert.That(settings.TextSelection.Assistant, Is.TypeOf<CustomHybridAssistant>());
        Assert.That(((CustomHybridAssistant)settings.TextSelection.Assistant).AssistantId, Is.EqualTo(targetAssistant.Id));
    }

    [AvaloniaTest]
    public void HybridAssistantSelector_SetsDataValidationErrorsForMissingInvalidAndUnsupportedModels()
    {
        var toolUnsupported = new CustomAssistant
        {
            Name = "NoTools",
            Configuration = new AdvancedAssistantConfiguration
            {
                Endpoint = "https://example.com/v1",
                ModelId = "text-only",
                SupportsToolCall = false,
                InputModalities = Modalities.Text
            }
        };
        var visionSupported = new CustomAssistant
        {
            Name = "Vision",
            Configuration = new AdvancedAssistantConfiguration
            {
                Endpoint = "https://example.com/v1",
                ModelId = "vision-model",
                SupportsToolCall = true,
                InputModalities = Modalities.Text | Modalities.Image
            }
        };
        var assistants = new ObservableCollection<CustomAssistant>([toolUnsupported, visionSupported]);

        var baseSelector = new HybridAssistantSelector
        {
            CustomAssistants = assistants,
            HybridAssistant = new AutoHybridAssistant()
        };
        var baseWindow = new Window { Content = baseSelector };
        baseWindow.Show();
        try
        {
            // Missing custom assistant
            baseSelector.HybridAssistant = new CustomHybridAssistant { AssistantId = Guid.CreateVersion7() };
            AssertValidationError(baseSelector, LocaleKey.HybridAssistant_ValidationError_MissingCustomAssistant);

            // Manual with empty ModelId
            baseSelector.HybridAssistant = new ManualHybridAssistant();
            AssertValidationError(baseSelector, LocaleKey.HybridAssistant_ValidationError_NotConfigured);

            // Manual Advanced without valid Endpoint
            var manualAdvanced = new AdvancedAssistantConfiguration
            {
                ModelId = "manual-model",
                Endpoint = "not-a-uri",
                SupportsToolCall = true
            };
            baseSelector.HybridAssistant = new ManualHybridAssistant
            {
                Assistant = new Assistant { Configuration = manualAdvanced }
            };
            AssertValidationError(baseSelector, LocaleKey.HybridAssistant_ValidationError_InvalidConfiguration);

            // Valid endpoint clears error on base selector
            manualAdvanced.Endpoint = "https://example.com/v1";
            AssertNoValidationError(baseSelector);

            // Base selector does not enforce model specializations
            baseSelector.SelectCustomAssistantCommand.Execute(toolUnsupported);
            AssertNoValidationError(baseSelector);
        }
        finally
        {
            baseWindow.Close();
        }

        // ToolApproval SystemAssistantSelector enforces SupportsToolCall
        var toolSelector = new SystemAssistantSelector(new SystemAssistant(ModelSpecializations.ToolApproval))
        {
            CustomAssistants = assistants,
            HybridAssistant = new AutoHybridAssistant()
        };
        var toolWindow = new Window { Content = toolSelector };
        toolWindow.Show();
        try
        {
            toolSelector.SelectCustomAssistantCommand.Execute(toolUnsupported);
            AssertValidationError(toolSelector, LocaleKey.HybridAssistant_ValidationError_ToolCallNotSupported);

            toolUnsupported.Configuration.SupportsToolCall = true;
            AssertNoValidationError(toolSelector);
        }
        finally
        {
            toolWindow.Close();
        }

        // ImageUnderstanding SystemAssistantSelector enforces Modalities.Image
        var visionSelector = new SystemAssistantSelector(new SystemAssistant(ModelSpecializations.ImageUnderstanding))
        {
            CustomAssistants = assistants,
            HybridAssistant = new AutoHybridAssistant()
        };
        var visionWindow = new Window { Content = visionSelector };
        visionWindow.Show();
        try
        {
            visionSelector.SelectCustomAssistantCommand.Execute(toolUnsupported);
            AssertValidationError(visionSelector, LocaleKey.HybridAssistant_ValidationError_ImageInputNotSupported);

            visionSelector.SelectCustomAssistantCommand.Execute(visionSupported);
            AssertNoValidationError(visionSelector);
        }
        finally
        {
            visionWindow.Close();
        }

        static void AssertValidationError(HybridAssistantSelector target, string expectedKey)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(DataValidationErrors.GetHasErrors(target), Is.True);
                Assert.That(
                    DataValidationErrors.GetErrors(target),
                    Is.EqualTo(new[] { new DynamicLocaleKey(expectedKey) }));
            }
        }

        static void AssertNoValidationError(HybridAssistantSelector target)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(DataValidationErrors.GetHasErrors(target), Is.False);
                Assert.That(DataValidationErrors.GetErrors(target), Is.Null.Or.Empty);
            }
        }
    }
}
