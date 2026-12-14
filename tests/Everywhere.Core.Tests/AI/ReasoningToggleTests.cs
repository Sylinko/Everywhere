using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.VisualTree;
using Everywhere.AI;
using Everywhere.Configuration;
using Everywhere.Configuration.Engine;
using Everywhere.Configuration.Migrations;
using Everywhere.Core.I18N;
using Everywhere.I18N;
using Everywhere.ValueConverters;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Everywhere.Core.Tests.AI;

public sealed class ReasoningToggleTests
{
    [Test]
    public void CapabilitiesParser_ParsesToggleEffortAndDeduplicatesNone()
    {
        var pureToggle = ReasoningCapabilitiesParser.Parse([("toggle", null)]);
        var hybrid = ReasoningCapabilitiesParser.Parse([
            ("toggle", null),
            ("effort", ["low", "medium", "high", "low"])
        ]);
        var effortWithNone = ReasoningCapabilitiesParser.Parse([
            ("toggle", null),
            ("effort", ["none", "low", "high"])
        ]);
        var conflicting = ReasoningCapabilitiesParser.Parse([
            ("toggle", null),
            ("effort", ["low", "high"]),
            ("effort", ["medium"])
        ]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pureToggle.SupportsToggle, Is.True);
            Assert.That(pureToggle.EffortValues, Is.Empty);
            Assert.That(pureToggle.HasReasoning, Is.True);
            Assert.That(pureToggle.HasEffortChoices, Is.False);

            Assert.That(hybrid.SupportsToggle, Is.True);
            Assert.That(hybrid.EffortValues.ToArray(), Is.EqualTo(new[] { "low", "medium", "high" }));

            Assert.That(effortWithNone.SupportsToggle, Is.False);
            Assert.That(effortWithNone.EffortValues.ToArray(), Is.EqualTo(new[] { "none", "low", "high" }));

            Assert.That(conflicting.SupportsToggle, Is.True);
            Assert.That(conflicting.EffortValues, Is.Empty);
        }
    }

    [Test]
    public void Resolver_PureToggleAndHybrid_HonorsOffDefaultOnWithoutLeakingEffort()
    {
        var pureToggleCaps = new ReasoningCapabilities(true, default);
        var hybridCaps = new ReasoningCapabilities(true, ["low", "medium", "high", "xhigh"]);
        var pureEffortCaps = new ReasoningCapabilities(false, ["low", "medium", "high"]);

        var pureDefault = ReasoningEffortResolver.Resolve(null, null, ReasoningToggleState.Default, pureToggleCaps);
        var pureOff = ReasoningEffortResolver.Resolve(null, null, ReasoningToggleState.Off, pureToggleCaps);
        var pureOn = ReasoningEffortResolver.Resolve(null, null, ReasoningToggleState.On, pureToggleCaps);

        var hybridDefault = ReasoningEffortResolver.Resolve(null, "xhigh", ReasoningToggleState.Default, hybridCaps);
        var hybridOff = ReasoningEffortResolver.Resolve(null, "xhigh", ReasoningToggleState.Off, hybridCaps);
        var hybridOn = ReasoningEffortResolver.Resolve(null, "xhigh", ReasoningToggleState.On, hybridCaps);

        var effortDefault = ReasoningEffortResolver.Resolve(null, null, ReasoningToggleState.Default, pureEffortCaps);
        var effortOff = ReasoningEffortResolver.Resolve(null, "high", ReasoningToggleState.Off, pureEffortCaps);
        var customNoneOverride = ReasoningEffortResolver.Resolve("none|low|high", "none", ReasoningToggleState.Default, hybridCaps);
        var nonToggleProtocolOff = ReasoningEffortResolver.Resolve(null, null, ReasoningToggleState.Off, pureToggleCaps, supportsProtocolToggle: false);
        var nonToggleProtocolEffort = ReasoningEffortResolver.Resolve(null, "low", ReasoningToggleState.Off, hybridCaps, supportsProtocolToggle: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pureDefault.CanToggle, Is.True);
            Assert.That(pureDefault.EffortValues, Is.Empty);
            Assert.That(pureDefault.Mode, Is.EqualTo(ReasoningMode.Default));
            Assert.That(pureDefault.EffectiveEffort, Is.Null);

            Assert.That(pureOff.CanToggle, Is.True);
            Assert.That(pureOff.EffortValues, Is.Empty);
            Assert.That(pureOff.Mode, Is.EqualTo(ReasoningMode.Disabled));
            Assert.That(pureOff.EffectiveEffort, Is.Null);

            Assert.That(pureOn.CanToggle, Is.True);
            Assert.That(pureOn.EffortValues, Is.Empty);
            Assert.That(pureOn.Mode, Is.EqualTo(ReasoningMode.Enabled));
            Assert.That(pureOn.EffectiveEffort, Is.Null);

            Assert.That(hybridDefault.CanToggle, Is.True);
            Assert.That(hybridDefault.Mode, Is.EqualTo(ReasoningMode.Default));
            Assert.That(hybridDefault.EffectiveEffort, Is.Null);

            Assert.That(hybridOff.Mode, Is.EqualTo(ReasoningMode.Disabled));
            Assert.That(hybridOff.EffectiveEffort, Is.Null);

            Assert.That(hybridOn.Mode, Is.EqualTo(ReasoningMode.Enabled));
            Assert.That(hybridOn.EffectiveEffort, Is.EqualTo("xhigh"));

            Assert.That(effortDefault.CanToggle, Is.False);
            Assert.That(effortDefault.Mode, Is.EqualTo(ReasoningMode.Enabled));
            Assert.That(effortDefault.EffectiveEffort, Is.EqualTo("medium"));

            Assert.That(effortOff.Mode, Is.EqualTo(ReasoningMode.Disabled));
            Assert.That(effortOff.EffectiveEffort, Is.Null);

            Assert.That(customNoneOverride.CanToggle, Is.False);
            Assert.That(customNoneOverride.Mode, Is.EqualTo(ReasoningMode.Enabled));
            Assert.That(customNoneOverride.EffectiveEffort, Is.EqualTo("none"));

            Assert.That(nonToggleProtocolOff.CanToggle, Is.False);
            Assert.That(nonToggleProtocolOff.Mode, Is.EqualTo(ReasoningMode.Default));
            Assert.That(nonToggleProtocolOff.EffectiveEffort, Is.Null);

            Assert.That(nonToggleProtocolEffort.CanToggle, Is.False);
            Assert.That(nonToggleProtocolEffort.Mode, Is.EqualTo(ReasoningMode.Enabled));
            Assert.That(nonToggleProtocolEffort.EffectiveEffort, Is.EqualTo("low"));
        }
    }

    [Test]
    public void SchemaOptions_ReasoningToggleSupport_IsRestrictedToOpenAIAndAnthropic()
    {
        var openAI = new OpenAIOptions { ReasoningToggle = ReasoningToggleState.Off };
        var anthropic = new AnthropicOptions { ReasoningToggle = ReasoningToggleState.On };
        var responses = new OpenAIResponsesOptions();
        var google = new GoogleOptions();
        var googleInteractions = new GoogleInteractionsOptions();
        var mistral = new MistralOptions();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(openAI, Is.InstanceOf<ToggleableReasoningModelSchemaOptions>());
            Assert.That(anthropic, Is.InstanceOf<ToggleableReasoningModelSchemaOptions>());
            Assert.That(responses, Is.Not.InstanceOf<ToggleableReasoningModelSchemaOptions>());
            Assert.That(google, Is.Not.InstanceOf<ToggleableReasoningModelSchemaOptions>());
            Assert.That(googleInteractions, Is.Not.InstanceOf<ToggleableReasoningModelSchemaOptions>());
            Assert.That(mistral, Is.Not.InstanceOf<ToggleableReasoningModelSchemaOptions>());

            static bool HasToggleItem(ReasoningModelSchemaOptions options) =>
                options.SettingsItems
                    .SelectMany(static item => item is SettingsGroupItem { Children: { } children } ? children : (IEnumerable<SettingsItem>)[item])
                    .Any(static i => i.HeaderKey is DynamicLocaleKey { Key: LocaleKey.ReasoningModelSchemaOptions_ReasoningToggle_Header });

            Assert.That(HasToggleItem(openAI), Is.True);
            Assert.That(HasToggleItem(anthropic), Is.True);
            Assert.That(HasToggleItem(responses), Is.False);
            Assert.That(HasToggleItem(google), Is.False);
            Assert.That(HasToggleItem(googleInteractions), Is.False);
            Assert.That(HasToggleItem(mistral), Is.False);

            Assert.That(JsonSerializer.Serialize(openAI), Does.Contain("ReasoningToggle"));
            Assert.That(JsonSerializer.Serialize(anthropic), Does.Contain("ReasoningToggle"));
            Assert.That(JsonSerializer.Serialize(responses), Does.Not.Contain("ReasoningToggle"));
            Assert.That(JsonSerializer.Serialize(google), Does.Not.Contain("ReasoningToggle"));
            Assert.That(JsonSerializer.Serialize(googleInteractions), Does.Not.Contain("ReasoningToggle"));
            Assert.That(JsonSerializer.Serialize(mistral), Does.Not.Contain("ReasoningToggle"));
        }
    }

    [Test]
    public void SnapshotMapper_Copy_PreservesDefaultReasoningCapabilities()
    {
        var source = new PresetAssistantConfiguration
        {
            ProviderId = "xiaomi",
            ModelId = "mimo-v2.6-pro",
            Schema = ModelProviderSchema.OpenAIResponses,
            DefaultReasoningCapabilities = new ReasoningCapabilities(true, ["low", "high"])
        };

        var copy = (PresetAssistantConfiguration)AssistantSnapshotMapper.Copy(source);
        source.DefaultReasoningCapabilities = ReasoningCapabilities.None;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(copy.DefaultReasoningCapabilities.SupportsToggle, Is.True);
            Assert.That(copy.DefaultReasoningCapabilities.EffortValues.ToArray(), Is.EqualTo(new[] { "low", "high" }));
        }
    }

    [Test]
    public void Migration_ReasoningToggleSettings_MigratesLegacyFieldsIdempotentlyWithoutCreatingSections()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"everywhere-migration-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(
                tempFile,
                """
                {
                  "Version": "0.9.1-canary.20261204.32",
                  "Model": {
                    "CustomAssistants": [
                      {
                        "Configuration": { "$type": "preset", "ProviderId": "deepseek", "Endpoint": "https://api.deepseek.com", "Schema": "OpenAI", "ModelId": "deepseek-v4-pro" },
                        "OpenAIOptions": { "ThinkingType": "enabled", "SelectedReasoningEffort": "high" }
                      },
                      {
                        "Configuration": { "$type": "advanced", "Endpoint": "https://example.invalid/v1", "Schema": "OpenAI", "ModelId": "custom-1" },
                        "OpenAIOptions": { "ThinkingType": "disabled" }
                      },
                      {
                        "Configuration": { "$type": "advanced", "Endpoint": "https://example.invalid/v1", "Schema": "OpenAI", "ModelId": "custom-2" },
                        "OpenAIOptions": { "ThinkingType": "auto" }
                      },
                      {
                        "Configuration": { "$type": "preset", "ProviderId": "anthropic", "Endpoint": "https://api.anthropic.com", "Schema": "Anthropic", "ModelId": "claude-opus-4-7" },
                        "AnthropicOptions": { "ThinkingConfig": "Disabled" }
                      },
                      {
                        "Configuration": { "$type": "preset", "ProviderId": "openai", "Endpoint": "https://api.openai.com/v1", "Schema": "OpenAIResponses", "ModelId": "gpt-5.4" },
                        "OpenAIResponsesOptions": { "SelectedReasoningEffort": "medium" }
                      },
                      {
                        "Configuration": { "$type": "official", "ModelId": "openai/gpt-5.4", "Schema": "OpenAIResponses" }
                      },
                      {
                        "Configuration": { "$type": "preset", "ProviderId": "deepseek", "Endpoint": "https://api.deepseek.com", "Schema": "OpenAI", "ModelId": "deepseek-v4-pro" },
                        "OpenAIOptions": { "ReasoningEffort": "high" }
                      },
                      {
                        "Configuration": { "$type": "preset", "ProviderId": "anthropic", "Endpoint": "https://api.anthropic.com", "Schema": "Anthropic", "ModelId": "claude-opus-4-7" },
                        "AnthropicOptions": { "ThinkingConfig": " Disabled ", "ThinkingEffort": "max" }
                      },
                      {
                        "Configuration": { "$type": "preset", "ProviderId": "anthropic", "Endpoint": "https://api.anthropic.com", "Schema": "Anthropic", "ModelId": "claude-opus-4-7" },
                        "AnthropicOptions": { "ThinkingConfig": "1" }
                      }
                    ]
                  },
                  "SystemAssistant": {
                    "TitleGeneration": {
                      "$type": "manual",
                      "Assistant": {
                        "Configuration": { "$type": "advanced", "Endpoint": "https://api.anthropic.com", "Schema": "Anthropic", "ModelId": "claude-haiku-4-5" },
                        "AnthropicOptions": { "ThinkingConfig": 1 }
                      }
                    }
                  },
                  "TextSelection": {
                    "Assistant": {
                      "$type": "manual",
                      "Assistant": {
                        "Configuration": { "$type": "advanced", "Endpoint": "https://example.invalid/v1", "Schema": "OpenAI", "ModelId": "qwen" },
                        "OpenAIOptions": { "ThinkingType": "disabled" }
                      }
                    }
                  }
                }
                """);

            var services = Substitute.For<IServiceProvider>();
            using var provider = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
                .AddSettingsMigration<_20261214180000_1_0_0_canary_20261215_41>()
                .BuildServiceProvider();

            var migrator = new SettingsMigrator(
                tempFile,
                provider,
                NullLogger.Instance,
                root =>
                {
                    var binder = new SettingsPatchBinder();
                    binder.Patch(root, new Settings(services));
                    Assert.That(binder.Diagnostics.Where(static d => d.Severity >= SettingsEngineDiagnosticSeverity.Error), Is.Empty);
                });

            migrator.Migrate();
            var afterFirstRun = File.ReadAllText(tempFile);

            // Idempotency check
            var parsedAgain = JsonNode.Parse(afterFirstRun)!.AsObject();
            Assert.That(new _20261214180000_1_0_0_canary_20261215_41().Migrate(parsedAgain), Is.False);

            var settings = new Settings(services);
            var rootNode = JsonNode.Parse(afterFirstRun)!.AsObject();
            new SettingsPatchBinder().Patch(rootNode, settings);

            using (Assert.EnterMultipleScope())
            {
                var a0 = settings.Model.CustomAssistants[0];
                Assert.That(a0.OpenAIOptions.ReasoningToggle, Is.EqualTo(ReasoningToggleState.On));
                Assert.That(a0.OpenAIOptions.ThinkingToggleFormat, Is.EqualTo(OpenAIReasoningToggleFormat.ThinkingType));
                Assert.That(a0.OpenAIOptions.ThinkingType, Is.Null);

                var a1 = settings.Model.CustomAssistants[1];
                Assert.That(a1.OpenAIOptions.ReasoningToggle, Is.EqualTo(ReasoningToggleState.Off));
                Assert.That(a1.OpenAIOptions.ThinkingToggleFormat, Is.EqualTo(OpenAIReasoningToggleFormat.ThinkingType));
                Assert.That(a1.OpenAIOptions.ThinkingType, Is.Null);

                var a2 = settings.Model.CustomAssistants[2];
                Assert.That(a2.OpenAIOptions.ThinkingToggleFormat, Is.EqualTo(OpenAIReasoningToggleFormat.Custom));
                Assert.That(a2.OpenAIOptions.ThinkingType, Is.EqualTo("auto"));

                var a3 = settings.Model.CustomAssistants[3];
                Assert.That(a3.AnthropicOptions.ReasoningToggle, Is.EqualTo(ReasoningToggleState.Off));
                Assert.That(a3.AnthropicOptions.ThinkingConfig, Is.EqualTo(AnthropicRequestThinkingConfig.Default));

                var a4 = settings.Model.CustomAssistants[4];
                Assert.That(rootNode["Model"]!["CustomAssistants"]![4]!["OpenAIResponsesOptions"]!.AsObject().ContainsKey("ReasoningToggle"), Is.False);
                Assert.That(a4.OpenAIResponsesOptions.SelectedReasoningEffort, Is.EqualTo("medium"));

                var officialJson = rootNode["Model"]!["CustomAssistants"]![5]!.AsObject();
                Assert.That(officialJson.ContainsKey("OpenAIOptions"), Is.False);
                Assert.That(officialJson.ContainsKey("AnthropicOptions"), Is.False);
                Assert.That(officialJson.ContainsKey("OpenAIResponsesOptions"), Is.False);

                var a6 = settings.Model.CustomAssistants[6];
                Assert.That(a6.OpenAIOptions.ReasoningToggle, Is.EqualTo(ReasoningToggleState.On));
                Assert.That(a6.OpenAIOptions.ReasoningEffort, Is.EqualTo("high"));

                var a7 = settings.Model.CustomAssistants[7];
                Assert.That(a7.AnthropicOptions.ReasoningToggle, Is.EqualTo(ReasoningToggleState.Off));
                Assert.That(a7.AnthropicOptions.ThinkingConfig, Is.EqualTo(AnthropicRequestThinkingConfig.Default));

                var a8 = settings.Model.CustomAssistants[8];
                Assert.That(a8.AnthropicOptions.ReasoningToggle, Is.EqualTo(ReasoningToggleState.Off));
                Assert.That(a8.AnthropicOptions.ThinkingConfig, Is.EqualTo(AnthropicRequestThinkingConfig.Default));

                // HybridAssistant is a serialized subtree with IgnoreReadOnlyProperties = true for get-only *Options properties,
                // so assert directly on the migrated JSON nodes for SystemAssistant and TextSelection slots.
                var sysTitleAnthropic = rootNode["SystemAssistant"]!["TitleGeneration"]!["Assistant"]!["AnthropicOptions"]!.AsObject();
                Assert.That(sysTitleAnthropic["ReasoningToggle"]?.GetValue<string>(), Is.EqualTo(nameof(ReasoningToggleState.Off)));
                Assert.That(sysTitleAnthropic["ThinkingConfig"]?.GetValue<string>(), Is.EqualTo(nameof(AnthropicRequestThinkingConfig.Default)));

                var selectionOpenAI = rootNode["TextSelection"]!["Assistant"]!["Assistant"]!["OpenAIOptions"]!.AsObject();
                Assert.That(selectionOpenAI["ReasoningToggle"]?.GetValue<string>(), Is.EqualTo(nameof(ReasoningToggleState.Off)));
                Assert.That(selectionOpenAI["ThinkingToggleFormat"]?.GetValue<string>(), Is.EqualTo(nameof(OpenAIReasoningToggleFormat.ThinkingType)));
                Assert.That(selectionOpenAI.ContainsKey(nameof(OpenAIOptions.ThinkingType)), Is.False);
            }
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [AvaloniaTest]
    public void ReasoningEffortSlider_HybridModel_MapsVirtualOffAndEffortLosslessly()
    {
        var slider = new ReasoningEffortSlider();
        var window = new Window { Content = slider, Width = 320, Height = 80 };
        window.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Everywhere.Core/"))
        {
            Source = new Uri("avares://Everywhere.Core/Views/Configuration/ReasoningEffortSlider.axaml")
        });

        try
        {
            window.Show();
            window.UpdateLayout();

            var hybridOptions = new OpenAIOptions();
            slider.DefaultReasoningCapabilities = new ReasoningCapabilities(true, ["low", "high", "max"]);
            slider.Options = hybridOptions;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(slider.IsToggleOnly, Is.False);
                Assert.That(slider.IsSliderVisible, Is.True);
                Assert.That(slider.Maximum, Is.EqualTo(3));
                Assert.That(hybridOptions.ReasoningToggle, Is.EqualTo(ReasoningToggleState.Default));
                Assert.That(hybridOptions.SelectedReasoningEffort, Is.Null);
            }

            // Selecting an explicit effort slot enables reasoning and stores the effort.
            slider.Value = 3;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(hybridOptions.ReasoningToggle, Is.EqualTo(ReasoningToggleState.On));
                Assert.That(hybridOptions.SelectedReasoningEffort, Is.EqualTo("max"));
            }

            // Dragging to virtual slot 0 sets ReasoningToggle = Off while preserving SelectedReasoningEffort.
            slider.Value = 0;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(hybridOptions.ReasoningToggle, Is.EqualTo(ReasoningToggleState.Off));
                Assert.That(hybridOptions.SelectedReasoningEffort, Is.EqualTo("max"));
            }

            // Re-enabling externally restores the preserved effort slot.
            hybridOptions.ReasoningToggle = ReasoningToggleState.On;
            Assert.That(slider.Value, Is.EqualTo(3));

            // Pure toggle hides the slider and shows toggle-only UI.
            slider.DefaultReasoningCapabilities = new ReasoningCapabilities(true, default);
            Assert.That(slider.IsToggleOnly, Is.True);
            Assert.That(slider.IsSliderVisible, Is.False);

            // Pure effort keeps exact effort slot count without a virtual Off slot.
            slider.DefaultReasoningCapabilities = new ReasoningCapabilities(false, ["none", "low", "medium", "high", "xhigh"]);
            Assert.That(slider.IsToggleOnly, Is.False);
            Assert.That(slider.IsSliderVisible, Is.True);
            Assert.That(slider.Maximum, Is.EqualTo(4));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void ReasoningEffortSlider_PressingThumbWhileDefault_CommitsEffortAndTurnsOn()
    {
        var slider = new ReasoningEffortSlider();
        var window = new Window { Width = 320, Height = 80 };
        window.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Everywhere.Core/"))
        {
            Source = new Uri("avares://Everywhere.Core/Views/Configuration/ReasoningEffortSlider.axaml")
        });
        window.Content = slider;

        try
        {
            window.Show();
            var hybridOptions = new OpenAIOptions();
            slider.DefaultReasoningCapabilities = new ReasoningCapabilities(true, ["low", "high", "max"]);
            slider.Options = hybridOptions;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var thumb = slider.GetVisualDescendants().OfType<Thumb>().FirstOrDefault(static t => t.Name == "PART_Thumb");
            Assert.That(thumb, Is.Not.Null);
            var thumbCenter = thumb!.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window);
            Assert.That(thumbCenter, Is.Not.Null);

            window.MouseDown(thumbCenter!.Value, MouseButton.Left);
            window.MouseUp(thumbCenter.Value, MouseButton.Left);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(hybridOptions.ReasoningToggle, Is.EqualTo(ReasoningToggleState.On));
                Assert.That(hybridOptions.SelectedReasoningEffort, Is.EqualTo("high"));
                Assert.That(slider.Value, Is.EqualTo(2));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    public void EffectiveValueConverter_UsesSuppliedLocalizedTextsAndProtocolToggleFlag()
    {
        var pureToggle = new ReasoningCapabilities(true, default);

        var offText = ReasoningEffortConverters.EffectiveValue.Convert(
            [null, null, ReasoningToggleState.Off, pureToggle, "关", "开"],
            typeof(string),
            null,
            CultureInfo.InvariantCulture);
        var onText = ReasoningEffortConverters.EffectiveValue.Convert(
            [null, null, ReasoningToggleState.On, pureToggle, "Off-Custom", "On-Custom"],
            typeof(string),
            null,
            CultureInfo.InvariantCulture);
        var ignoredOnNonToggleSchema = ReasoningEffortConverters.EffectiveValue.Convert(
            [null, null, null, pureToggle, "Off", "On"],
            typeof(string),
            null,
            CultureInfo.InvariantCulture);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(offText, Is.EqualTo("关"));
            Assert.That(onText, Is.EqualTo("On-Custom"));
            Assert.That(ignoredOnNonToggleSchema, Is.Null);
        }
    }

    [Test]
    public void ProviderGroup_MatchesVariant_MatchesEndpointAndKeywordsLikeMatchesQuery()
    {
        var xiaomiGroup = PresetModelTemplates.ProviderGroups.Single(static g => g.GroupId == "xiaomi");
        var standardVariant = xiaomiGroup.Variants.Single(static v => v.Id == "xiaomi");
        var tokenPlanVariant = xiaomiGroup.Variants.Single(static v => v.Id == "xiaomi-token-plan-cn");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(xiaomiGroup.MatchesQuery("api.xiaomimimo.com"), Is.True);
            Assert.That(PresetModelProviderGroup.MatchesVariant(standardVariant, "api.xiaomimimo.com"), Is.True);
            Assert.That(PresetModelProviderGroup.MatchesVariant(tokenPlanVariant, "api.xiaomimimo.com"), Is.False);
            Assert.That(PresetModelProviderGroup.MatchesVariant(tokenPlanVariant, "token"), Is.True);
        }
    }

    [AvaloniaTest]
    public void PresetModelProviderSelector_ExposesExpandCollapseAndValueAutomationPeer()
    {
        var xai = PresetModelTemplates.Providers.Single(static p => p.Id == "xai");
        var selector = new PresetModelProviderSelector
        {
            SelectedProvider = xai
        };
        var window = new Window { Content = selector, Width = 320, Height = 80 };
        window.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Everywhere.Core/"))
        {
            Source = new Uri("avares://Everywhere.Core/Views/Configuration/PresetModelProviderSelector.axaml")
        });

        try
        {
            window.Show();
            window.UpdateLayout();

            var peer = ControlAutomationPeer.CreatePeerForElement(selector);
            var expandCollapse = peer.GetProvider<IExpandCollapseProvider>();
            var valueProvider = peer.GetProvider<IValueProvider>();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(peer.GetAutomationControlType(), Is.EqualTo(AutomationControlType.ComboBox));
                Assert.That(expandCollapse, Is.Not.Null);
                Assert.That(valueProvider, Is.Not.Null);
                Assert.That(expandCollapse!.ExpandCollapseState, Is.EqualTo(ExpandCollapseState.Collapsed));
                Assert.That(valueProvider!.IsReadOnly, Is.True);
                Assert.That(valueProvider.Value, Is.EqualTo(xai.DisplayNameKey.ToString()));
            }

            expandCollapse!.Expand();
            Assert.That(expandCollapse.ExpandCollapseState, Is.EqualTo(ExpandCollapseState.Expanded));

            expandCollapse.Collapse();
            Assert.That(expandCollapse.ExpandCollapseState, Is.EqualTo(ExpandCollapseState.Collapsed));
        }
        finally
        {
            window.Close();
        }
    }
}