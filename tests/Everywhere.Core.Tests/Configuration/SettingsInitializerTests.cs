using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.AI;
using Everywhere.AI.Prompts.Database;
using Everywhere.Chat.Plugins;
using Everywhere.Collections;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Configuration.Engine;
using Everywhere.Extensions;
using Everywhere.TextSelection;
using Everywhere.Utilities;
using Everywhere.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Tabler.Avalonia;
using SettingsDescriptorProviderFactory = Everywhere.Configuration.Engine.SettingsDescriptorProviderFactory;

namespace Everywhere.Core.Tests.Configuration;

public sealed class SettingsInitializerTests
{
    [Test]
    public async Task InitializeAsync_MigratesLegacyScalarValues()
    {
        using var file = TestSettingsFile(
            """
            {
              "Version": "0.8.0",
              "SystemAssistant": { "TitleGeneration": { "AutoSelect": false, "Specializations": "title-generation" } },
              "Plugin": {
                "McpChatPlugins": [
                  { "Id": "11111111-1111-1111-1111-111111111111", "Stdio": null, "Http": { "Name": "test", "Endpoint": "https://example.com", "Headers": {}, "TransportMode": 0 } },
                  { "Id": "11111111-1111-1111-1111-111111111111", "Stdio": { "Name": "overridden", "Command": "test", "Arguments": [], "EnvironmentVariables": {} }, "Http": null },
                  { "Id": "22222222-2222-2222-2222-222222222222", "Stdio": null, "Http": { "Name": "remote", "Endpoint": "https://example.com", "Headers": { "X-Legacy": "legacy-val" }, "TransportMode": 0 } },
                  { "Id": "33333333-3333-3333-3333-333333333333", "Stdio": null, "Http": null }
                ],
                "WebSearchEngine": { "Providers": { "Official": { "Settings": { "Depth": "UltraFast" } } } }
              }
            }
            """);
        await using var serviceProvider = new ServiceCollection().BuildServiceProvider();
        using var engine = new SettingsInitializer(new Settings(serviceProvider), file.Path, serviceProvider, NullLoggerFactory.Instance);

        await ((IAsyncInitializer)engine).InitializeAsync(default);

        var root = Require(JsonNode.Parse(File.ReadAllText(file.Path))).AsObject();
        var titleGeneration = Require(Require(root["SystemAssistant"])["TitleGeneration"]).AsObject();
        var plugins = Require(Require(root["Plugin"])["McpChatPlugins"]).AsObject();
        var officialSettings = Require(
                Require(
                    Require(
                        Require(
                            Require(root["Plugin"])["WebSearchEngine"])["Providers"])["Official"])["Settings"])
            .AsObject();

        Assert.Multiple(() =>
        {
            Assert.That(titleGeneration["$type"]!.GetValue<string>(), Is.EqualTo("manual"));
            Assert.That(titleGeneration["Assistant"]!["Configuration"]!["Specializations"]!.GetValue<string>(), Is.EqualTo("TitleGeneration"));
            Assert.That(plugins, Has.Count.EqualTo(2));
            Assert.That(plugins["11111111-1111-1111-1111-111111111111"]!["$type"]!.GetValue<string>(), Is.EqualTo("stdio"));
            Assert.That(plugins["11111111-1111-1111-1111-111111111111"]!["Name"]!.GetValue<string>(), Is.EqualTo("overridden"));
            Assert.That(plugins["22222222-2222-2222-2222-222222222222"]!["$type"]!.GetValue<string>(), Is.EqualTo("sse"));
            Assert.That(plugins.ContainsKey("33333333-3333-3333-3333-333333333333"), Is.False);
            Assert.That(officialSettings["Depth"]!.GetValue<string>(), Is.EqualTo("UltraFast"));
            Assert.That(engine.Settings.SystemAssistant.TitleGeneration, Is.TypeOf<ManualHybridAssistant>());
            Assert.That(
                ((ManualHybridAssistant)engine.Settings.SystemAssistant.TitleGeneration).Assistant.Configuration.Specializations,
                Is.EqualTo(ModelSpecializations.TitleGeneration));
            Assert.That(engine.Settings.Plugin.McpChatPlugins, Has.Count.EqualTo(2));
            Assert.That(
                engine.Settings.Plugin.McpChatPlugins[Guid.Parse("11111111-1111-1111-1111-111111111111")],
                Is.TypeOf<StdioMcpTransportConfiguration>());
            Assert.That(
                engine.Settings.Plugin.McpChatPlugins[Guid.Parse("22222222-2222-2222-2222-222222222222")],
                Is.TypeOf<HttpMcpTransportConfiguration>());
            Assert.That(
                ((OfficialWebSearchEngineProvider)engine.Settings.Plugin.WebSearchEngine.Providers[WebSearchEngineProviderIds.Official]).Settings
                .Depth,
                Is.EqualTo(OfficialConnector.SearchDepth.UltraFast));
            Assert.That(engine.Diagnostics, Is.Empty);
        });

        var stdio = (StdioMcpTransportConfiguration)
            engine.Settings.Plugin.McpChatPlugins[Guid.Parse("11111111-1111-1111-1111-111111111111")];
        var http = (HttpMcpTransportConfiguration)
            engine.Settings.Plugin.McpChatPlugins[Guid.Parse("22222222-2222-2222-2222-222222222222")];
        Assert.That(http.Headers.Select(static kv => (kv.Key, kv.Value)), Is.EqualTo(new[] { ("X-Legacy", "legacy-val") }));
        stdio.Name = "updated";
        stdio.Arguments.Add("second");
        stdio.EnvironmentVariables.Add(new ObservableKeyValuePair<string, string?>("KEY", "value"));
        http.Headers.Add(new ObservableKeyValuePair<string, string>("Authorization", "token"));

        var updatedPlugins = Require(
                Require(engine.Storage.CreateSnapshot()["Plugin"])["McpChatPlugins"])
            .AsObject();
        var updatedStdio = Require(updatedPlugins["11111111-1111-1111-1111-111111111111"]).AsObject();
        var updatedHttp = Require(updatedPlugins["22222222-2222-2222-2222-222222222222"]).AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(updatedStdio["$type"]!.GetValue<string>(), Is.EqualTo("stdio"));
            Assert.That(updatedStdio["Name"]!.GetValue<string>(), Is.EqualTo("updated"));
            Assert.That(
                updatedStdio["Arguments"]!.AsArray().Select(static node => node!.GetValue<string>()),
                Is.EqualTo(new[] { "second" }));
            Assert.That(updatedStdio["EnvironmentVariables"]!["KEY"]!.GetValue<string>(), Is.EqualTo("value"));
            Assert.That(updatedHttp["Headers"]!["X-Legacy"]!.GetValue<string>(), Is.EqualTo("legacy-val"));
            Assert.That(updatedHttp["Headers"]!["Authorization"]!.GetValue<string>(), Is.EqualTo("token"));
            Assert.That(updatedPlugins.ContainsKey("22222222-2222-2222-2222-222222222222"), Is.True);
            Assert.That(engine.Diagnostics, Is.Empty);
        });
    }

    [Test]
    public async Task InitializeAsync_PatchesExistingSettingsRootAndPreservesVersionOnSave()
    {
        using var file = TestSettingsFile(
            """
            {
              "Version": "99.0.0",
              "Common": {
                "IsStatisticsEnabled": false
              }
            }
            """);
        await using var serviceProvider = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(serviceProvider);
        using var engine = new SettingsInitializer(settings, file.Path, serviceProvider, NullLoggerFactory.Instance);
        await ((IAsyncInitializer)engine).InitializeAsync(default);

        Assert.That(engine.Settings, Is.SameAs(settings));
        Assert.That(engine.Storage.CreateSnapshot()["Version"]?.GetValue<string>(), Is.EqualTo("99.0.0"));
        Assert.That(settings.Common.IsStatisticsEnabled, Is.False);
        Assert.That(engine.Diagnostics, Is.Empty);

        settings.Common.IsStatisticsEnabled = true;
        await engine.Storage.FlushAsync();

        var saved = Require(JsonNode.Parse(File.ReadAllText(file.Path)));
        Assert.Multiple(() =>
        {
            Assert.That(saved["Version"]?.GetValue<string>(), Is.EqualTo("99.0.0"));
            Assert.That(saved["Common"]?["IsStatisticsEnabled"]?.GetValue<bool>(), Is.True);
        });
    }

    [Test]
    public async Task InitializeAsync_RunsPureSettingsMigrationsWithoutPromptDatabaseServices()
    {
        using var file = TestSettingsFile(
            """
            {
              "Version": "0.7.0",
              "Shortcut": {
                "ChatWindow": {
                  "Key": "K",
                  "Modifiers": "Control, Shift"
                }
              }
            }
            """);
        await using var serviceProvider = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(serviceProvider);
        using var engine = new SettingsInitializer(settings, file.Path, serviceProvider, NullLoggerFactory.Instance);

        await ((IAsyncInitializer)engine).InitializeAsync(default);

        var root = Require(JsonNode.Parse(File.ReadAllText(file.Path))).AsObject();
        var chatWindow = Require(Require(root["Shortcut"])["ChatWindow"]).AsObject();
        var main = Require(chatWindow["Main"]).AsObject();

        Assert.Multiple(() =>
        {
            Assert.That(Require(main["Key"]).GetValue<string>(), Is.EqualTo("K"));
            Assert.That(Require(main["Modifiers"]).GetValue<string>(), Is.EqualTo("Control, Shift"));
            Assert.That(chatWindow.ContainsKey("Key"), Is.False);
            Assert.That(chatWindow.ContainsKey("Modifiers"), Is.False);
            Assert.That(engine.Diagnostics, Is.Empty);
        });
    }

    [Test]
    public async Task InitializeAsync_MigratesLegacyLucideColoredIconsToTabler()
    {
        using var file = TestSettingsFile(
            """
            {
              "Version": "0.9.0-canary.20261123.29",
              "Model": {
                "CustomAssistants": [
                  {
                    "Id": "11111111-1111-1111-1111-111111111111",
                    "Name": "Primary",
                    "Icon": { "Type": "Lucide", "Kind": "Bot" }
                  },
                  {
                    "Id": "22222222-2222-2222-2222-222222222222",
                    "Name": "SharedAlias",
                    "Icon": { "Type": "Lucide", "Kind": "Zap" }
                  },
                  {
                    "Id": "33333333-3333-3333-3333-333333333333",
                    "Name": "Emoji",
                    "Icon": { "Type": "Text", "Kind": "AArrowDown", "Text": "😀" }
                  }
                ]
              },
              "TextSelection": {
                "ToolbarActions": [
                  {
                    "$type": "built-in",
                    "StrategyId": "builtin.text-translate",
                    "IconOverride": { "Type": "Lucide", "Kind": "GraduationCap" }
                  },
                  {
                    "$type": "custom",
                    "Name": "Cleanup",
                    "Prompt": "Clean",
                    "Icon": { "Type": "Lucide", "Kind": "Trash2" }
                  }
                ]
              }
            }
            """);
        await using var serviceProvider = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(serviceProvider);
        using var engine = new SettingsInitializer(settings, file.Path, serviceProvider, NullLoggerFactory.Instance);

        await ((IAsyncInitializer)engine).InitializeAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(engine.Diagnostics, Is.Empty);

            Assert.That(settings.Model.CustomAssistants[0].Icon?.Type, Is.EqualTo(ColoredIconType.Tabler));
            Assert.That(settings.Model.CustomAssistants[0].Icon?.Kind, Is.EqualTo(TablerIconKind.Robot));

            Assert.That(settings.Model.CustomAssistants[1].Icon?.Type, Is.EqualTo(ColoredIconType.Tabler));
            Assert.That(settings.Model.CustomAssistants[1].Icon?.Kind, Is.EqualTo(TablerIconKind.Bolt));

            Assert.That(settings.Model.CustomAssistants[2].Icon?.Type, Is.EqualTo(ColoredIconType.Text));
            Assert.That(settings.Model.CustomAssistants[2].Icon?.Kind, Is.EqualTo(TablerIconKind.ArrowDown));
            Assert.That(settings.Model.CustomAssistants[2].Icon?.Text, Is.EqualTo("😀"));

            var builtInAction = (BuiltInTextSelectionToolbarAction)settings.TextSelection.ToolbarActions[0];
            Assert.That(builtInAction.IconOverride?.Type, Is.EqualTo(ColoredIconType.Tabler));
            Assert.That(builtInAction.IconOverride?.Kind, Is.EqualTo(TablerIconKind.School));

            var customAction = (CustomTextSelectionToolbarAction)settings.TextSelection.ToolbarActions[1];
            Assert.That(customAction.Icon.Type, Is.EqualTo(ColoredIconType.Tabler));
            Assert.That(customAction.Icon.Kind, Is.EqualTo(TablerIconKind.Trash));
        });
    }

    [Test]
    public async Task InitializeAsync_WhenMigrationsAlreadyApplied_DoesNotResolvePromptDatabaseFactory()
    {
        using var file = TestSettingsFile("""{"Version":"99.0.0"}""");
        await using var serviceProvider = new ServiceCollection()
            .AddSingleton<IDbContextFactory<PromptDbContext>>(_ => throw new InvalidOperationException("Database factory must not be resolved."))
            .BuildServiceProvider();
        using var engine = new SettingsInitializer(new Settings(serviceProvider), file.Path, serviceProvider, NullLoggerFactory.Instance);

        await ((IAsyncInitializer)engine).InitializeAsync(CancellationToken.None);

        Assert.That(engine.Storage.CreateSnapshot()["Version"]?.GetValue<string>(), Is.EqualTo("99.0.0"));
    }

    [Test]
    public async Task InitializeAsync_WithPromptMigration_LeavesSharedFactoryOwnedByRootProvider()
    {
        using var file = TestSettingsFile("""{"Version":"0.8.0"}""");
        var factory = new TrackingPromptDbContextFactory();

        await using (var serviceProvider = new ServiceCollection()
                         .AddSingleton<IDbContextFactory<PromptDbContext>>(_ => factory)
                         .BuildServiceProvider())
        {
            using var engine = new SettingsInitializer(new Settings(serviceProvider), file.Path, serviceProvider, NullLoggerFactory.Instance);

            await ((IAsyncInitializer)engine).InitializeAsync(CancellationToken.None);

            Assert.That(factory.IsDisposed, Is.False);
        }

        Assert.That(factory.IsDisposed, Is.True);
    }

    [Test, NonParallelizable, Platform("Win,MacOsX")]
    public async Task InitializeAsync_After059Upgrade_RetriesLegacyKeyWithoutOverwritingTheReplacement()
    {
        const string previousVersion = "0.9.0-canary.20261022.27";
        const string legacyService = "com.sylinko.everywhere.apikeys";
        var id = Guid.NewGuid();
        var account = id.ToString("N");
        using var file = TestSettingsFile(
            $$"""
              { "Version": "{{previousVersion}}", "Model": { "ApiKeys": [{ "Id": "{{id}}", "Name": "model" }] } }
              """);
        using var provider = new ServiceCollection().BuildServiceProvider();
        using var scope = new SecretStoreScope();
        var store = scope.Store;
        store.EnumerateAccounts(legacyService).Returns([account]);
        store.GetSecret(legacyService, account).Returns("saved");
        store.GetSecret(ApiKey.ServiceName, account).Returns((string?)null, "saved");
        var shouldFailDeletion = true;
        store.When(item => item.DeleteSecret(legacyService, account))
            .Do(_ =>
            {
                if (shouldFailDeletion)
                {
                    throw new IOException("Deletion refused");
                }
            });
        using var engine = new SettingsInitializer(new Settings(provider), file.Path, provider, NullLoggerFactory.Instance);

        await Assert.ThrowsAsync<IOException>(() => ((IAsyncInitializer)engine).InitializeAsync(default));
        Assert.That(Require(JsonNode.Parse(File.ReadAllText(file.Path)))["Version"]?.ToString(), Is.EqualTo(previousVersion));

        shouldFailDeletion = false;
        await ((IAsyncInitializer)engine).InitializeAsync(default);
        Assert.That(engine.Storage.CreateSnapshot()["Version"]?.GetValue<string>(), Is.Not.EqualTo(previousVersion));
        store.Received(1).SetSecret(ApiKey.ServiceName, account, "saved");
        store.Received(2).DeleteSecret(legacyService, account);
    }

    [Test]
    public void AddSettings_RegistersRuntimeSettingsAndInitializerOrder()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Pass("AddSettings registers Windows-only settings controls in Windows builds.");
            return;
        }

        using var serviceProvider = new ServiceCollection()
            .AddLogging()
            .AddSettings()
            .BuildServiceProvider();

        Assert.That(serviceProvider.GetRequiredService<Settings>(), Is.Not.Null);
        Assert.That(serviceProvider.GetRequiredService<IModSettingsRegistry>(), Is.Not.Null);

        var registrations = serviceProvider.GetServices<AsyncInitializerRegistration>().ToList();
        Assert.That(
            registrations.Select(r => r.Index),
            Is.EqualTo(
                new[]
                {
                    AsyncInitializerIndex.Settings,
                    AsyncInitializerIndex.Database - 1
                }));
    }

    [Test]
    public void DefaultDescriptorProvider_UsesGeneratedSettingsDescriptorProvider()
    {
        var provider = SettingsDescriptorProviderFactory.Create();

        var descriptor = provider.GetDescriptor(typeof(Settings));

        Assert.That(provider.GetType().Name, Is.EqualTo("GeneratedSettingsDescriptorProvider"));
        Assert.That(descriptor.FindProperty(nameof(Settings.Common)), Is.Not.Null);
    }

    [Test]
    public void GeneratedDescriptor_IncludesSerializedDictionaryValueType()
    {
        var provider = SettingsDescriptorProviderFactory.Create();

        var descriptor = provider.GetDescriptor(typeof(McpTransportConfiguration));

        Assert.Multiple(() =>
        {
            Assert.That(descriptor.IsSerializedSubtree, Is.True);
            Assert.That(descriptor.GetType().Name, Does.Not.Contain("Reflection"));
        });
    }

    [Test]
    public void GeneratedDescriptor_UsesSinglePropertyKindAndDoesNotCreateDiCategory()
    {
        var provider = SettingsDescriptorProviderFactory.Create();
        var descriptor = provider.GetDescriptor(typeof(Settings));

        var common = descriptor.FindProperty(nameof(Settings.Common));

        Assert.That(common, Is.Not.Null);
        if (common is null)
        {
            return;
        }

        Assert.That(common.Kind, Is.EqualTo(SettingsPropertyKind.Object));
        var childDescriptor = common.ChildDescriptor;
        Assert.That(childDescriptor, Is.Not.Null);
        if (childDescriptor is null)
        {
            return;
        }

        Assert.That(childDescriptor.TryCreateInstance(null, out _), Is.False);
        Assert.That(typeof(ISettingsPropertyDescriptor).GetProperty("CollectionBinding"), Is.Null);
    }

    [Test]
    public void GeneratedDescriptor_TreatsApiKeyIdAsCreationInitializer()
    {
        var provider = SettingsDescriptorProviderFactory.Create();
        var descriptor = provider.GetDescriptor(typeof(ApiKey));

        var id = descriptor.FindProperty(nameof(ApiKey.Id));
        var name = descriptor.FindProperty(nameof(ApiKey.Name));

        Assert.Multiple(() =>
        {
            Assert.That(id, Is.Not.Null);
            Assert.That(id?.Flags, Is.EqualTo(SettingsPropertyFlags.CanInitialize));
            Assert.That(name, Is.Not.Null);
            Assert.That(
                name?.Flags,
                Is.EqualTo(SettingsPropertyFlags.CanWrite | SettingsPropertyFlags.AllowsNull));
        });
    }

    [Test]
    public void Patch_CreatesApiKeyWithInitOnlyIdFromJson()
    {
        var apiKeyId = Guid.Parse("018fe8f2-3d4a-7c1b-9a2f-2d994c37a001");
        var root = Require(
                JsonNode.Parse(
                    $$"""
                      {
                        "Model": {
                          "ApiKeys": [
                            {
                              "Id": "{{apiKeyId:D}}",
                              "Name": "primary"
                            }
                          ]
                        }
                      }
                      """))
            .AsObject();
        using var serviceProvider = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(serviceProvider);
        var binder = new SettingsPatchBinder();

        binder.Patch(root, settings);

        Assert.Multiple(() =>
        {
            Assert.That(settings.Model.ApiKeys, Has.Count.EqualTo(1));
            Assert.That(settings.Model.ApiKeys[0].Id, Is.EqualTo(apiKeyId));
            Assert.That(settings.Model.ApiKeys[0].Name, Is.EqualTo("primary"));
            Assert.That(binder.Diagnostics, Is.Empty);
        });
    }

    [Test]
    public void Patch_MissingApiKeyIdKeepsApiKeyDefaultId()
    {
        var root = Require(
                JsonNode.Parse(
                    """
                    {
                      "Model": {
                        "ApiKeys": [
                          {
                            "Name": "generated"
                          }
                        ]
                      }
                    }
                    """))
            .AsObject();
        using var serviceProvider = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(serviceProvider);
        var binder = new SettingsPatchBinder();

        binder.Patch(root, settings);

        Assert.Multiple(() =>
        {
            Assert.That(settings.Model.ApiKeys, Has.Count.EqualTo(1));
            Assert.That(settings.Model.ApiKeys[0].Id, Is.Not.EqualTo(Guid.Empty));
            Assert.That(settings.Model.ApiKeys[0].Name, Is.EqualTo("generated"));
            Assert.That(binder.Diagnostics, Is.Empty);
        });
    }

    [Test]
    public void Patch_InvalidApiKeyIdReportsPropertyDiagnosticAndKeepsDefaultId()
    {
        var root = Require(
                JsonNode.Parse(
                    """
                    {
                      "Model": {
                        "ApiKeys": [
                          {
                            "Id": "not-a-guid",
                            "Name": "fallback"
                          }
                        ]
                      }
                    }
                    """))
            .AsObject();
        using var serviceProvider = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(serviceProvider);
        var binder = new SettingsPatchBinder();

        binder.Patch(root, settings);

        Assert.Multiple(() =>
        {
            Assert.That(settings.Model.ApiKeys, Has.Count.EqualTo(1));
            Assert.That(settings.Model.ApiKeys[0].Id, Is.Not.EqualTo(Guid.Empty));
            Assert.That(settings.Model.ApiKeys[0].Name, Is.EqualTo("fallback"));
            Assert.That(
                binder.Diagnostics.Any(d =>
                    d.Kind == SettingsEngineDiagnosticKind.ScalarConversionFailure &&
                    d.Path == "Model.ApiKeys.0.Id"),
                Is.True);
            Assert.That(binder.Diagnostics.Any(d => d.Path == "Model.ApiKeys.0"), Is.False);
        });
    }

    [Test]
    public void Patch_ReflectionFallbackCreatesObjectWithInitOnlyProperty()
    {
        var id = Guid.Parse("018fe8f2-3d4a-7c1b-9a2f-2d994c37a002");
        using var file = TestSettingsFile(
            $$"""
              {
                "CreatedInit": {
                  "Id": "{{id:D}}",
                  "Name": "reflection"
                }
              }
              """);
        using var store = JsonSettingsStorage.Load(file.Path);
        var target = new TestRoot();

        new SettingsPatchBinder().Patch(store.CreateSnapshot(), target);

        Assert.Multiple(() =>
        {
            Assert.That(target.CreatedInit, Is.Not.Null);
            Assert.That(target.CreatedInit?.Id, Is.EqualTo(id));
            Assert.That(target.CreatedInit?.Name, Is.EqualTo("reflection"));
        });
    }

    [Test]
    public void Patch_PreservesExistingObjectReferences()
    {
        using var file = TestSettingsFile(
            """
            {
              "Section": {
                "Name": "from-json"
              },
              "GetterOnly": {
                "Name": "getter-json"
              }
            }
            """);
        using var store = JsonSettingsStorage.Load(file.Path);

        var target = new TestRoot();
        var section = target.Section;
        var getterOnly = target.GetterOnly;

        new SettingsPatchBinder().Patch(store.CreateSnapshot(), target);

        Assert.That(target.Section, Is.SameAs(section));
        Assert.That(target.GetterOnly, Is.SameAs(getterOnly));
        Assert.That(target.Section.Name, Is.EqualTo("from-json"));
        Assert.That(target.GetterOnly.Name, Is.EqualTo("getter-json"));
    }

    [Test]
    public void Patch_NullableContainerPropertiesAcceptExplicitNull()
    {
        using var file = TestSettingsFile(
            """
            {
              "NullableSection": null,
              "NullableItems": null,
              "NullableItemMap": null
            }
            """);
        using var store = JsonSettingsStorage.Load(file.Path);
        var target = new TestRoot();
        var binder = new SettingsPatchBinder();

        binder.Patch(store.CreateSnapshot(), target);

        Assert.Multiple(() =>
        {
            Assert.That(target.NullableSection, Is.Null);
            Assert.That(target.NullableItems, Is.Null);
            Assert.That(target.NullableItemMap, Is.Null);
            Assert.That(binder.Diagnostics, Is.Empty);
        });
    }

    [Test]
    public void Patch_ListPatchesExistingItemsByIndexAndRemovesTail()
    {
        using var file = TestSettingsFile(
            """
            {
              "Items": [
                { "Name": "one" },
                { "Name": "two" }
              ]
            }
            """);
        using var store = JsonSettingsStorage.Load(file.Path);

        var target = new TestRoot();
        var first = new TestItem { Name = "old-one" };
        var second = new TestItem { Name = "old-two" };
        var removed = new TestItem { Name = "old-three" };
        target.Items.Add(first);
        target.Items.Add(second);
        target.Items.Add(removed);
        var items = target.Items;

        new SettingsPatchBinder().Patch(store.CreateSnapshot(), target);

        Assert.That(target.Items, Is.SameAs(items));
        Assert.That(target.Items, Has.Count.EqualTo(2));
        Assert.That(target.Items[0], Is.SameAs(first));
        Assert.That(target.Items[1], Is.SameAs(second));
        Assert.That(target.Items.Select(i => i.Name), Is.EqualTo(new[] { "one", "two" }));
    }

    [Test]
    public void Patch_ListAppendsNewObjectItems()
    {
        using var file = TestSettingsFile(
            """
            {
              "Items": [
                { "Name": "one" },
                { "Name": "two" }
              ]
            }
            """);
        using var store = JsonSettingsStorage.Load(file.Path);

        var target = new TestRoot();
        var first = new TestItem { Name = "old" };
        target.Items.Add(first);
        var items = target.Items;

        new SettingsPatchBinder().Patch(store.CreateSnapshot(), target);

        Assert.That(target.Items, Is.SameAs(items));
        Assert.That(target.Items, Has.Count.EqualTo(2));
        Assert.That(target.Items[0], Is.SameAs(first));
        Assert.That(target.Items[0].Name, Is.EqualTo("one"));
        Assert.That(target.Items[1].Name, Is.EqualTo("two"));
    }

    [Test]
    public void Patch_ScalarListReplacesItemsByIndexAndRemovesTail()
    {
        using var file = TestSettingsFile("""{ "Numbers": [1, 2] }""");
        using var store = JsonSettingsStorage.Load(file.Path);

        var target = new TestRoot();
        target.Numbers.Add(9);
        target.Numbers.Add(8);
        target.Numbers.Add(7);
        var numbers = target.Numbers;

        new SettingsPatchBinder().Patch(store.CreateSnapshot(), target);

        Assert.That(target.Numbers, Is.SameAs(numbers));
        Assert.That(target.Numbers.ToArray(), Is.EqualTo(new[] { 1, 2 }));
    }

    [Test]
    public void Patch_NonNullableCollectionElementsRejectNullAndPreserveExistingValues()
    {
        using var file = TestSettingsFile(
            """
            {
              "Items": [null],
              "ItemArray": [null],
              "ItemMap": { "entry": null }
            }
            """);
        using var store = JsonSettingsStorage.Load(file.Path);
        var target = new TestRoot();
        var item = new TestItem { Name = "list" };
        var arrayItem = new TestItem { Name = "array" };
        var mappedItem = new TestItem { Name = "dictionary" };
        target.Items.Add(item);
        target.ItemArray = [arrayItem];
        target.ItemMap["entry"] = mappedItem;
        var binder = new SettingsPatchBinder();

        binder.Patch(store.CreateSnapshot(), target);

        Assert.Multiple(() =>
        {
            Assert.That(target.Items[0], Is.SameAs(item));
            Assert.That(target.ItemArray[0], Is.SameAs(arrayItem));
            Assert.That(target.ItemMap["entry"], Is.SameAs(mappedItem));
            Assert.That(binder.Diagnostics.Any(d => d.Path == "Items.0"), Is.True);
            Assert.That(binder.Diagnostics.Any(d => d.Path == "ItemArray.0"), Is.True);
            Assert.That(binder.Diagnostics.Any(d => d.Path == "ItemMap.entry"), Is.True);
        });
    }

    [Test]
    public void Patch_NullableCollectionElementsAcceptNull()
    {
        using var file = TestSettingsFile(
            """
            {
              "NullableElements": [null],
              "NullableDictionaryValues": { "entry": null }
            }
            """);
        using var store = JsonSettingsStorage.Load(file.Path);
        var target = new TestRoot();
        target.NullableElements.Add(new TestItem { Name = "list" });
        target.NullableDictionaryValues["entry"] = new TestItem { Name = "dictionary" };
        var binder = new SettingsPatchBinder();

        binder.Patch(store.CreateSnapshot(), target);

        Assert.Multiple(() =>
        {
            Assert.That(target.NullableElements, Is.EqualTo(new TestItem?[] { null }));
            Assert.That(target.NullableDictionaryValues.ContainsKey("entry"), Is.True);
            Assert.That(target.NullableDictionaryValues["entry"], Is.Null);
            Assert.That(binder.Diagnostics, Is.Empty);
        });
    }

    [Test]
    public void Patch_CreationInitializerHonorsNullableInputContract()
    {
        using var file = TestSettingsFile(
            """
            {
              "CreatedInit": {
                "RequiredName": null,
                "OptionalName": null
              }
            }
            """);
        using var store = JsonSettingsStorage.Load(file.Path);
        var target = new TestRoot();
        var binder = new SettingsPatchBinder();

        binder.Patch(store.CreateSnapshot(), target);

        Assert.Multiple(() =>
        {
            Assert.That(target.CreatedInit, Is.Not.Null);
            Assert.That(target.CreatedInit?.RequiredName, Is.EqualTo("required-default"));
            Assert.That(target.CreatedInit?.OptionalName, Is.Null);
            Assert.That(binder.Diagnostics.Count(d => d.Path == "CreatedInit.RequiredName"), Is.EqualTo(1));
            Assert.That(binder.Diagnostics.Any(d => d.Path == "CreatedInit.OptionalName"), Is.False);
        });
    }

    [Test]
    public void Patch_DictionaryPatchesExistingObjectValuesAndAddsAndRemovesKeys()
    {
        using var file = TestSettingsFile(
            """
            {
              "ItemMap": {
                "keep": { "Name": "new" },
                "add": { "Name": "added" }
              }
            }
            """);
        using var store = JsonSettingsStorage.Load(file.Path);

        var target = new TestRoot();
        var kept = new TestItem { Name = "old" };
        target.ItemMap["keep"] = kept;
        target.ItemMap["remove"] = new TestItem { Name = "remove" };
        var itemMap = target.ItemMap;

        new SettingsPatchBinder().Patch(store.CreateSnapshot(), target);

        Assert.That(target.ItemMap, Is.SameAs(itemMap));
        Assert.That(target.ItemMap.Keys, Is.EquivalentTo(new[] { "keep", "add" }));
        Assert.That(target.ItemMap["keep"], Is.SameAs(kept));
        Assert.That(target.ItemMap["keep"].Name, Is.EqualTo("new"));
        Assert.That(target.ItemMap["add"].Name, Is.EqualTo("added"));
    }

    [Test]
    public void Patch_DictionaryValueConversionFailureKeepsOldValue()
    {
        using var file = TestSettingsFile("""{ "Scores": { "bad": "not-int", "good": 7 } }""");
        using var store = JsonSettingsStorage.Load(file.Path);

        var target = new TestRoot();
        target.Scores["bad"] = 5;
        target.Scores["remove"] = 9;
        var scores = target.Scores;
        var binder = new SettingsPatchBinder();

        binder.Patch(store.CreateSnapshot(), target);

        Assert.That(target.Scores, Is.SameAs(scores));
        Assert.That(target.Scores["bad"], Is.EqualTo(5));
        Assert.That(target.Scores["good"], Is.EqualTo(7));
        Assert.That(target.Scores.ContainsKey("remove"), Is.False);
        Assert.That(binder.Diagnostics.Any(d => d.Kind == SettingsEngineDiagnosticKind.ScalarConversionFailure), Is.True);
    }

    [Test]
    public void Patch_DictionaryConvertsIntegerKeysFromJsonMemberNames()
    {
        using var file = TestSettingsFile("""{ "NumberedNames": { "1": "one", "2": "two" } }""");
        using var store = JsonSettingsStorage.Load(file.Path);

        var target = new TestRoot();
        target.NumberedNames[9] = "remove";
        var numberedNames = target.NumberedNames;

        new SettingsPatchBinder().Patch(store.CreateSnapshot(), target);

        Assert.That(target.NumberedNames, Is.SameAs(numberedNames));
        Assert.That(target.NumberedNames.Keys, Is.EquivalentTo(new[] { 1, 2 }));
        Assert.That(target.NumberedNames[1], Is.EqualTo("one"));
        Assert.That(target.NumberedNames[2], Is.EqualTo("two"));
    }

    [Test]
    public void Patch_DictionaryInvalidKeyReportsDiagnosticAndSkipsEntry()
    {
        using var file = TestSettingsFile("""{ "NumberedNames": { "bad": "bad", "1": "one" } }""");
        using var store = JsonSettingsStorage.Load(file.Path);

        var target = new TestRoot();
        var binder = new SettingsPatchBinder();

        binder.Patch(store.CreateSnapshot(), target);

        Assert.That(target.NumberedNames.Keys, Is.EqualTo(new[] { 1 }));
        Assert.That(target.NumberedNames[1], Is.EqualTo("one"));
        Assert.That(binder.Diagnostics.Any(d => d.Kind == SettingsEngineDiagnosticKind.ScalarConversionFailure), Is.True);
    }

    [Test]
    public void Patch_DictionaryKeepsEnumKeyConversionWorking()
    {
        using var file = TestSettingsFile("""{ "EnumNames": { "First": "one", "Second": "two" } }""");
        using var store = JsonSettingsStorage.Load(file.Path);

        var target = new TestRoot();

        new SettingsPatchBinder().Patch(store.CreateSnapshot(), target);

        Assert.That(target.EnumNames.Keys, Is.EquivalentTo(new[] { TestDictionaryKey.First, TestDictionaryKey.Second }));
        Assert.That(target.EnumNames[TestDictionaryKey.First], Is.EqualTo("one"));
        Assert.That(target.EnumNames[TestDictionaryKey.Second], Is.EqualTo("two"));
    }

    [Test]
    public void Patch_ReadOnlyDictionaryOnlyPatchesExistingObjectValues()
    {
        using var file = TestSettingsFile(
            """
            {
              "ReadOnlyItems": {
                "existing": { "Name": "new" },
                "new": { "Name": "added" }
              }
            }
            """);
        using var store = JsonSettingsStorage.Load(file.Path);

        var target = new TestRoot();
        var readOnlyItems = target.ReadOnlyItems;
        var existing = target.ReadOnlyItems["existing"];

        new SettingsPatchBinder().Patch(store.CreateSnapshot(), target);

        Assert.That(target.ReadOnlyItems, Is.SameAs(readOnlyItems));
        Assert.That(target.ReadOnlyItems["existing"], Is.SameAs(existing));
        Assert.That(target.ReadOnlyItems["existing"].Name, Is.EqualTo("new"));
        Assert.That(target.ReadOnlyItems.ContainsKey("new"), Is.False);
    }

    [Test]
    public void Patch_WritableReadOnlyListFallsBackToWholePropertyReplacement()
    {
        using var file = TestSettingsFile("""{ "WritableReadOnlyNumbers": [1, 2] }""");
        using var store = JsonSettingsStorage.Load(file.Path);

        var target = new TestRoot();
        var original = target.WritableReadOnlyNumbers;

        new SettingsPatchBinder().Patch(store.CreateSnapshot(), target);

        Assert.That(target.WritableReadOnlyNumbers, Is.Not.SameAs(original));
        Assert.That(target.WritableReadOnlyNumbers.ToArray(), Is.EqualTo(new[] { 1, 2 }));
    }

    [Test]
    public void Patch_GetterOnlyReadOnlyListReportsDiagnostic()
    {
        using var file = TestSettingsFile("""{ "GetterOnlyReadOnlyNumbers": [1, 2] }""");
        using var store = JsonSettingsStorage.Load(file.Path);

        var target = new TestRoot();
        var original = target.GetterOnlyReadOnlyNumbers;
        var binder = new SettingsPatchBinder();

        binder.Patch(store.CreateSnapshot(), target);

        Assert.That(target.GetterOnlyReadOnlyNumbers, Is.SameAs(original));
        Assert.That(target.GetterOnlyReadOnlyNumbers.ToArray(), Is.EqualTo(new[] { 9 }));
        Assert.That(binder.Diagnostics.Any(d => d.Kind == SettingsEngineDiagnosticKind.UnsupportedShape), Is.True);
    }

    [Test]
    public void Patch_PrunesUnknownKeysWhenPolicyRequestsIt()
    {
        using var file = TestSettingsFile(
            """
            {
              "Strict": {
                "Name": "known",
                "Unknown": true
              }
            }
            """);
        using var store = JsonSettingsStorage.Load(file.Path);

        var target = new TestRoot();
        var root = store.CreateSnapshot();

        new SettingsPatchBinder().Patch(root, target);

        var strict = Require(root["Strict"]).AsObject();
        Assert.That(target.Strict.Name, Is.EqualTo("known"));
        Assert.That(strict.ContainsKey("Unknown"), Is.False);
    }

    [Test]
    public void Patch_SerializedSubtreeFailureKeepsExistingValue()
    {
        using var file = TestSettingsFile("""{ "Serialized": "bad-shape" }""");
        using var store = JsonSettingsStorage.Load(file.Path);

        var target = new TestRoot();
        var original = target.Serialized;
        var binder = new SettingsPatchBinder();

        binder.Patch(store.CreateSnapshot(), target);

        Assert.That(target.Serialized, Is.SameAs(original));
        Assert.That(target.Serialized.Value, Is.EqualTo(42));
        Assert.That(binder.Diagnostics.Any(d => d.Kind == SettingsEngineDiagnosticKind.SerializedSubtreeFailure), Is.True);
    }

    [Test]
    public void WriteObservedPath_PreservesUnknownSiblingKeys()
    {
        using var file = TestSettingsFile(
            """
            {
              "Section": {
                "Name": "old",
                "Unknown": true
              }
            }
            """);
        using var store = JsonSettingsStorage.Load(file.Path);
        var binder = new SettingsPatchBinder();
        var descriptor = binder.GetDescriptor(typeof(TestRoot));
        var target = new TestRoot();

        target.Section.Name = "new";
        binder.WriteObservedPath(
            store,
            descriptor,
            target,
            ObservedPath(
                DeepObserverPathSegment.Property("Section"),
                DeepObserverPathSegment.Property("Name")),
            "new");

        var section = Require(store.CreateSnapshot()["Section"]).AsObject();
        Assert.That(Require(section["Name"]).GetValue<string>(), Is.EqualTo("new"));
        Assert.That(Require(section["Unknown"]).GetValue<bool>(), Is.True);
    }

    [Test]
    public void WriteObservedPath_HonorsJsonPropertyName()
    {
        using var file = TestSettingsFile("""{ "Renamed": { "json_name": "old" } }""");
        using var store = JsonSettingsStorage.Load(file.Path);
        var binder = new SettingsPatchBinder();
        var descriptor = binder.GetDescriptor(typeof(TestRoot));
        var target = new TestRoot();

        target.Renamed.Name = "new";
        binder.WriteObservedPath(
            store,
            descriptor,
            target,
            ObservedPath(
                DeepObserverPathSegment.Property("Renamed"),
                DeepObserverPathSegment.Property("Name")),
            "new");

        var renamed = Require(store.CreateSnapshot()["Renamed"]).AsObject();
        Assert.That(Require(renamed["json_name"]).GetValue<string>(), Is.EqualTo("new"));
        Assert.That(renamed.ContainsKey("Name"), Is.False);
    }

    [Test]
    public void WriteObservedPath_WritesRuntimeValuesAsJsonTypes()
    {
        using var file = TestSettingsFile("{}");
        using var store = JsonSettingsStorage.Load(file.Path);
        var binder = new SettingsPatchBinder();
        var descriptor = binder.GetDescriptor(typeof(TestRoot));
        var target = new TestRoot();

        target.Count = 3;
        binder.WriteObservedPath(
            store,
            descriptor,
            target,
            ObservedPath(DeepObserverPathSegment.Property("Count")),
            3);

        var count = Require(store.CreateSnapshot()["Count"]);
        Assert.That(count.GetValueKind(), Is.EqualTo(JsonValueKind.Number));
        Assert.That(count.GetValue<int>(), Is.EqualTo(3));
    }

    [Test]
    public void WriteObservedPath_TreatsDictionaryNumericKeysAsObjectProperties()
    {
        using var file = TestSettingsFile("{}");
        using var store = JsonSettingsStorage.Load(file.Path);
        var binder = new SettingsPatchBinder();
        var descriptor = binder.GetDescriptor(typeof(TestRoot));
        var target = new TestRoot();

        target.Scores["0"] = 9;
        binder.WriteObservedPath(
            store,
            descriptor,
            target,
            ObservedPath(
                DeepObserverPathSegment.Property("Scores"),
                DeepObserverPathSegment.DictionaryKey("0")),
            9);

        var scores = Require(store.CreateSnapshot()["Scores"]).AsObject();
        Assert.That(Require(scores["0"]).GetValueKind(), Is.EqualTo(JsonValueKind.Number));
        Assert.That(Require(scores["0"]).GetValue<int>(), Is.EqualTo(9));
    }

    [Test]
    public void WriteObservedPath_PreservesDictionaryKeyDelimiters()
    {
        using var file = TestSettingsFile("{}");
        using var store = JsonSettingsStorage.Load(file.Path);
        var binder = new SettingsPatchBinder();
        var descriptor = binder.GetDescriptor(typeof(TestRoot));
        var target = new TestRoot();

        target.Scores["provider:key"] = 9;
        binder.WriteObservedPath(
            store,
            descriptor,
            target,
            ObservedPath(
                DeepObserverPathSegment.Property("Scores"),
                DeepObserverPathSegment.DictionaryKey("provider:key")),
            9);

        var scores = Require(store.CreateSnapshot()["Scores"]).AsObject();
        Assert.That(Require(scores["provider:key"]).GetValue<int>(), Is.EqualTo(9));
        Assert.That(scores, Has.Count.EqualTo(1));
    }

    [Test]
    public void WriteObservedPath_TreatsCollectionIndexesAsArrayIndexes()
    {
        using var file = TestSettingsFile("""{ "Items": [ { "Name": "old" } ] }""");
        using var store = JsonSettingsStorage.Load(file.Path);
        var binder = new SettingsPatchBinder();
        var descriptor = binder.GetDescriptor(typeof(TestRoot));
        var target = new TestRoot();

        target.Items.Add(new TestItem { Name = "new" });
        binder.WriteObservedPath(
            store,
            descriptor,
            target,
            ObservedPath(
                DeepObserverPathSegment.Property("Items"),
                DeepObserverPathSegment.CollectionIndex(0),
                DeepObserverPathSegment.Property("Name")),
            "new");

        var items = Require(store.CreateSnapshot()["Items"]).AsArray();
        Assert.That(Require(Require(items[0])["Name"]).GetValue<string>(), Is.EqualTo("new"));
    }

    [Test]
    [NonParallelizable]
    public async Task InitializeAsync_TavilyApiKeyChanges_PersistsSelectionAcrossReload()
    {
        using var storeScope = new SecretStoreScope();
        using var file = TestSettingsFile("""{ "Version": "99.0.0" }""");
        using var serviceProvider = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(serviceProvider);
        var id = Guid.CreateVersion7();

        using (var engine = new SettingsInitializer(settings, file.Path, serviceProvider, NullLoggerFactory.Instance))
        {
            await ((IAsyncInitializer)engine).InitializeAsync(default);
            settings.Plugin.WebSearchEngine.ApiKeys.Add(new ApiKey { Id = id, Name = "Tavily test" });
            var tavily = (ApiKeyWebSearchEngineProvider)settings.Plugin.WebSearchEngine.Providers[WebSearchEngineProviderIds.Tavily];
            tavily.ApiKey = id;

            Assert.That(engine.Diagnostics, Is.Empty);
            var providers = Require(Require(Require(engine.Storage.CreateSnapshot()["Plugin"])["WebSearchEngine"])["Providers"]);
            Assert.That(Require(Require(providers["Tavily"])["ApiKey"]).GetValue<Guid>(), Is.EqualTo(id));
        }

        var reloadedSettings = new Settings(serviceProvider);
        using var reloadedEngine = new SettingsInitializer(reloadedSettings, file.Path, serviceProvider, NullLoggerFactory.Instance);
        await ((IAsyncInitializer)reloadedEngine).InitializeAsync(default);

        var reloadedTavily = (ApiKeyWebSearchEngineProvider)reloadedSettings.Plugin.WebSearchEngine.Providers[WebSearchEngineProviderIds.Tavily];
        Assert.Multiple(() =>
        {
            Assert.That(reloadedTavily.ApiKey, Is.EqualTo(id));
            Assert.That(reloadedSettings.Plugin.WebSearchEngine.ApiKeys.Single().Id, Is.EqualTo(id));
            Assert.That(reloadedEngine.Diagnostics, Is.Empty);
        });
    }

    [TestCase(nameof(PolymorphicRoot.Dictionary))]
    [TestCase(nameof(PolymorphicRoot.List))]
    [TestCase(nameof(PolymorphicRoot.Array))]
    [TestCase(nameof(PolymorphicRoot.InterfaceItem))]
    [TestCase(nameof(PolymorphicRoot.AbstractItem))]
    [TestCase(nameof(PolymorphicRoot.BaseItem))]
    public void WriteObservedPath_PolymorphicMember_WritesRenamedRuntimeProperty(string propertyName)
    {
        using var file = TestSettingsFile("{}");
        using var store = JsonSettingsStorage.Load(file.Path);
        var binder = new SettingsPatchBinder();
        var item = new DerivedSettingsItem { Id = Guid.CreateVersion7() };
        var target = new PolymorphicRoot(item);
        var segments = new List<DeepObserverPathSegment> { DeepObserverPathSegment.Property(propertyName) };
        if (propertyName == nameof(PolymorphicRoot.Dictionary))
        {
            segments.Add(DeepObserverPathSegment.DictionaryKey("provider:key"));
        }
        else if (propertyName is nameof(PolymorphicRoot.List) or nameof(PolymorphicRoot.Array))
        {
            segments.Add(DeepObserverPathSegment.CollectionIndex(0));
        }

        segments.Add(DeepObserverPathSegment.Property(nameof(DerivedSettingsItem.Id)));
        binder.WriteObservedPath(store, binder.GetDescriptor(typeof(PolymorphicRoot)), target, new DeepObserverPath(segments.ToArray()), item.Id);

        var node = Require(store.CreateSnapshot()[propertyName]);
        if (propertyName == nameof(PolymorphicRoot.Dictionary))
        {
            node = Require(node["provider:key"]);
        }
        else if (propertyName is nameof(PolymorphicRoot.List) or nameof(PolymorphicRoot.Array))
        {
            node = Require(node[0]);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Require(node["api_key"]).GetValue<Guid>(), Is.EqualTo(item.Id));
            Assert.That(node.AsObject().ContainsKey(nameof(DerivedSettingsItem.Id)), Is.False);
            Assert.That(binder.Diagnostics, Is.Empty);
        });
    }

    [TestCase(nameof(PolymorphicRoot.Transports))]
    [TestCase(nameof(PolymorphicRoot.TransportList))]
    [TestCase(nameof(PolymorphicRoot.Transport))]
    public void WriteObservedPath_SerializedPolymorphicMember_PreservesWholeSubtreeAndDiscriminator(string propertyName)
    {
        using var file = TestSettingsFile("{}");
        using var store = JsonSettingsStorage.Load(file.Path);
        var binder = new SettingsPatchBinder();
        var target = new PolymorphicRoot(new DerivedSettingsItem());
        var transport = (StdioMcpTransportConfiguration)target.Transport;
        transport.Command = "updated";
        var segments = new List<DeepObserverPathSegment> { DeepObserverPathSegment.Property(propertyName) };
        if (propertyName == nameof(PolymorphicRoot.Transports))
        {
            segments.Add(DeepObserverPathSegment.DictionaryKey("stdio"));
        }
        else if (propertyName == nameof(PolymorphicRoot.TransportList))
        {
            segments.Add(DeepObserverPathSegment.CollectionIndex(0));
        }

        segments.Add(DeepObserverPathSegment.Property(nameof(StdioMcpTransportConfiguration.Command)));
        binder.WriteObservedPath(
            store,
            binder.GetDescriptor(typeof(PolymorphicRoot)),
            target,
            new DeepObserverPath(segments.ToArray()),
            transport.Command);

        var node = Require(store.CreateSnapshot()[propertyName]);
        if (propertyName == nameof(PolymorphicRoot.Transports))
        {
            node = Require(node["stdio"]);
        }
        else if (propertyName == nameof(PolymorphicRoot.TransportList))
        {
            node = Require(node[0]);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Require(node["$type"]).GetValue<string>(), Is.EqualTo("stdio"));
            Assert.That(Require(node["Command"]).GetValue<string>(), Is.EqualTo("updated"));
            Assert.That(Require(node["Name"]).GetValue<string>(), Is.EqualTo("test transport"));
            Assert.That(binder.Diagnostics, Is.Empty);
        });
    }

    [TestCase("unknown")]
    [TestCase("ignored")]
    [TestCase("missing-key")]
    [TestCase("missing-index")]
    [TestCase("null-parent")]
    public void WriteObservedPath_UnresolvablePath_ReportsFailureWithoutChangingDocument(string scenario)
    {
        using var file = TestSettingsFile("""{ "Unknown": true }""");
        using var store = JsonSettingsStorage.Load(file.Path);
        var binder = new SettingsPatchBinder();
        var target = new PolymorphicRoot(new DerivedSettingsItem());
        var path = scenario switch
        {
            "unknown" => ObservedPath(DeepObserverPathSegment.Property("Unknown")),
            "ignored" => ObservedPath(DeepObserverPathSegment.Property(nameof(PolymorphicRoot.Ignored))),
            "missing-key" => ObservedPath(
                DeepObserverPathSegment.Property(nameof(PolymorphicRoot.Dictionary)),
                DeepObserverPathSegment.DictionaryKey("missing"),
                DeepObserverPathSegment.Property(nameof(DerivedSettingsItem.Id))),
            "missing-index" => ObservedPath(
                DeepObserverPathSegment.Property(nameof(PolymorphicRoot.List)),
                DeepObserverPathSegment.CollectionIndex(1),
                DeepObserverPathSegment.Property(nameof(DerivedSettingsItem.Id))),
            "null-parent" => ObservedPath(
                DeepObserverPathSegment.Property(nameof(PolymorphicRoot.NullableItem)),
                DeepObserverPathSegment.Property(nameof(DerivedSettingsItem.Id))),
            _ => throw new AssertionException("Unexpected scenario.")
        };
        var snapshot = store.CreateSnapshot();

        binder.WriteObservedPath(store, binder.GetDescriptor(typeof(PolymorphicRoot)), target, path, Guid.CreateVersion7());

        Assert.Multiple(() =>
        {
            Assert.That(binder.Diagnostics.Select(diagnostic => diagnostic.Kind), Is.EqualTo(new[] { SettingsEngineDiagnosticKind.WriteFailure }));
            Assert.That(binder.Diagnostics.Single().Exception, Is.TypeOf<InvalidOperationException>());
            Assert.That(JsonNode.DeepEquals(store.CreateSnapshot(), snapshot), Is.True);
        });
    }

    [Test]
    public void Store_DistinguishesNumericObjectPropertyFromArrayIndex()
    {
        using var file = TestSettingsFile("{}");
        using var store = JsonSettingsStorage.Load(file.Path);

        store.ReplaceSubtree(
            new SettingsJsonPath([SettingsJsonPathSegment.Property("0")]),
            JsonValue.Create("property"));
        store.ReplaceSubtree(
            new SettingsJsonPath([SettingsJsonPathSegment.Property("Array"), SettingsJsonPathSegment.Index(0)]),
            JsonValue.Create("array"));

        var root = store.CreateSnapshot();
        Assert.That(Require(root["0"]).GetValue<string>(), Is.EqualTo("property"));
        Assert.That(Require(Require(root["Array"]).AsArray()[0]).GetValue<string>(), Is.EqualTo("array"));
    }

    [Test]
    public async Task Store_FlushAsyncWritesPendingChanges()
    {
        using var file = TestSettingsFile("{}");
        using var store = JsonSettingsStorage.Load(file.Path);

        store.ReplaceSubtree(
            new SettingsJsonPath([SettingsJsonPathSegment.Property("Count")]),
            JsonValue.Create(5));
        await store.FlushAsync();

        var root = Require(JsonNode.Parse(File.ReadAllText(file.Path))).AsObject();
        Assert.That(Require(root["Count"]).GetValue<int>(), Is.EqualTo(5));
    }

    [Test]
    public async Task Store_DebouncedSaveEventuallyWritesChanges()
    {
        using var file = TestSettingsFile("{}");
        using var store = JsonSettingsStorage.Load(file.Path);

        store.ReplaceSubtree(
            new SettingsJsonPath([SettingsJsonPathSegment.Property("Name")]),
            JsonValue.Create("debounced"));

        await Task.Delay(800);

        var root = Require(JsonNode.Parse(File.ReadAllText(file.Path))).AsObject();
        Assert.That(Require(root["Name"]).GetValue<string>(), Is.EqualTo("debounced"));
    }

    [Test]
    public async Task Store_ConcurrentWritesProduceValidJson()
    {
        using var file = TestSettingsFile("{}");
        using var store = JsonSettingsStorage.Load(file.Path);

        var tasks = Enumerable.Range(0, 40)
            .Select(i => Task.Run(() =>
                store.ReplaceSubtree(
                    new SettingsJsonPath([SettingsJsonPathSegment.Property("Values"), SettingsJsonPathSegment.Property(i.ToString())]),
                    JsonValue.Create(i))));

        await Task.WhenAll(tasks);
        await store.FlushAsync();

        var values = Require(Require(JsonNode.Parse(await File.ReadAllTextAsync(file.Path)))["Values"]).AsObject();
        Assert.That(values, Has.Count.EqualTo(40));
        Assert.That(Require(values["39"]).GetValue<int>(), Is.EqualTo(39));
    }

    [Test]
    public void Store_WriteFailureAddsDiagnosticAndDeletesTemporaryFiles()
    {
        using var directory = new TempDirectory();
        var invalidTarget = Path.Combine(directory.Path, "settings-directory");
        Directory.CreateDirectory(invalidTarget);
        using var store = JsonSettingsStorage.Load(invalidTarget);

        store.ReplaceSubtree(
            new SettingsJsonPath([SettingsJsonPathSegment.Property("Name")]),
            JsonValue.Create("cannot-write-over-directory"));
        Assert.That(async () => await store.FlushAsync(), Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());

        Assert.That(store.Diagnostics.Any(d => d.Kind == SettingsEngineDiagnosticKind.WriteFailure), Is.True);
        Assert.That(Directory.GetFiles(directory.Path), Is.Empty);
    }

    [Test]
    public async Task RequestHeaders_SourceGeneratedSerialization_RoundTripsOnAssistantAndMcpConfiguration()
    {
        var assistantId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var mcpId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        using var file = TestSettingsFile(
            $$"""
            {
              "Version": "99.0.0",
              "Model": {
                "CustomAssistants": [
                  {
                    "Id": "{{assistantId}}",
                    "Name": "Header Assistant",
                    "RequestHeaders": {
                      "X-Initial": "v1"
                    },
                    "Configuration": {
                      "$type": "advanced",
                      "Schema": "OpenAI",
                      "Endpoint": "https://example.com/v1",
                      "ModelId": "gpt-4o"
                    }
                  }
                ]
              },
              "Plugin": {
                "McpChatPlugins": {
                  "{{mcpId}}": {
                    "$type": "sse",
                    "Name": "remote",
                    "Endpoint": "https://mcp.example.com",
                    "Headers": {
                      "Authorization": "Bearer initial",
                      "authorization": "duplicate",
                      "Bad Name": "keep me"
                    },
                    "TransportMode": 0
                  }
                }
              }
            }
            """);

        await using var serviceProvider = new ServiceCollection().BuildServiceProvider();
        using var engine = new SettingsInitializer(new Settings(serviceProvider), file.Path, serviceProvider, NullLoggerFactory.Instance);
        await ((IAsyncInitializer)engine).InitializeAsync(default);

        var assistant = engine.Settings.Model.CustomAssistants.Single();
        var mcp = (HttpMcpTransportConfiguration)engine.Settings.Plugin.McpChatPlugins[mcpId];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(assistant.RequestHeaders.Select(static kv => (kv.Key, kv.Value)), Is.EqualTo(new[] { ("X-Initial", "v1") }));
            Assert.That(mcp.Headers, Has.Count.EqualTo(3));
            Assert.That(mcp.Headers.GetEffectiveHeaders().Keys, Is.EquivalentTo(new[] { "Authorization" }));
            Assert.That(mcp.Headers.FirstErrorKey, Is.Not.Null);
            Assert.That(mcp.GetErrors(nameof(mcp.Headers)), Is.Empty);
            Assert.That(mcp.Validate(), Is.True);
            Assert.That(engine.Diagnostics, Is.Empty);
        }

        // Adding, editing, and removing RequestHeaders must persist cleanly without reflection metadata.
        var added = new ObservableKeyValuePair<string, string>(string.Empty, string.Empty);
        assistant.RequestHeaders.Add(added);
        added.Key = "X-Custom";
        added.Value = "v2";
        assistant.RequestHeaders[0].Value = "v1-updated";
        assistant.RequestHeaders.RemoveAt(0);
        mcp.Headers.Add(new ObservableKeyValuePair<string, string>("X-New", "new"));

        await engine.Storage.FlushAsync();
        var diskRoot = Require(JsonNode.Parse(await File.ReadAllTextAsync(file.Path))).AsObject();
        var diskHeaders = diskRoot["Model"]!["CustomAssistants"]![0]!["RequestHeaders"]!.AsObject();
        var diskMcpHeaders = diskRoot["Plugin"]!["McpChatPlugins"]![mcpId.ToString()]!["Headers"]!.AsObject();

        // Also verify standalone McpTransportConfiguration source-generated serializer context used when cloning/editing MCP forms.
        var mcpJson = JsonSerializer.Serialize<McpTransportConfiguration>(
            mcp,
            McpTransportConfigurationJsonSerializerContext.Default.McpTransportConfiguration);
        var roundTrippedMcp = (HttpMcpTransportConfiguration?)JsonSerializer.Deserialize(
            mcpJson,
            McpTransportConfigurationJsonSerializerContext.Default.McpTransportConfiguration);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(diskHeaders.ContainsKey("X-Initial"), Is.False);
            Assert.That(diskHeaders["X-Custom"]!.GetValue<string>(), Is.EqualTo("v2"));
            Assert.That(engine.Diagnostics, Is.Empty);
            Assert.That(roundTrippedMcp, Is.Not.Null);
            Assert.That(diskMcpHeaders["Bad Name"]!.GetValue<string>(), Is.EqualTo("keep me"));
            Assert.That(diskMcpHeaders["authorization"]!.GetValue<string>(), Is.EqualTo("duplicate"));
            Assert.That(roundTrippedMcp!.Headers.Select(static kv => (kv.Key, kv.Value)),
                Is.EqualTo(mcp.Headers.Select(static kv => (kv.Key, kv.Value))));
        }
    }

    [Test]
    public async Task SettingsEngine_WithPrunePolicyAtRoot_PrunesUnknownKeysInStorageAndPreservesVersion()
    {
        using var file = TestSettingsFile(
            """
            {
              "Version": "2.0.0",
              "Value": 42,
              "ObsoleteKey": "stale"
            }
            """);
        var model = new PrunableRoot();
        var storage = JsonSettingsStorage.Load(file.Path);
        var binder = new SettingsPatchBinder(new ReflectionSettingsDescriptorProvider());
        await using (var engine = new SettingsEngine<PrunableRoot>(model, storage, binder))
        {
            Assert.That(model.Value, Is.EqualTo(42));
            Assert.That(engine.Diagnostics, Is.Empty);
            model.Value = 99;
        }

        var saved = Require(JsonNode.Parse(await File.ReadAllTextAsync(file.Path))).AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(saved["Version"]?.GetValue<string>(), Is.EqualTo("2.0.0"));
            Assert.That(saved["Value"]?.GetValue<int>(), Is.EqualTo(99));
            Assert.That(saved.ContainsKey("ObsoleteKey"), Is.False);
        });
    }

    private static DeepObserverPath ObservedPath(params DeepObserverPathSegment[] segments) => new(segments);

    private static TempSettingsFile TestSettingsFile(string json) => new(json);

    private static JsonNode Require(JsonNode? node) =>
        node ?? throw new AssertionException("Expected JSON node to exist.");

    private sealed class TestRoot
    {
        public TestSection Section { get; set; } = new();
        public TestSection GetterOnly { get; } = new();
        public ObservableCollection<TestItem> Items { get; } = [];
        public TestItem[] ItemArray { get; set; } = [];
        public ObservableCollection<TestItem>? NullableItems { get; set; } = [];
        public ObservableCollection<TestItem?> NullableElements { get; } = [];
        public ObservableCollection<int> Numbers { get; } = [];
        public Dictionary<string, int> Scores { get; } = [];
        public Dictionary<string, TestItem> ItemMap { get; } = [];
        public Dictionary<string, TestItem>? NullableItemMap { get; set; } = [];
        public Dictionary<string, TestItem?> NullableDictionaryValues { get; } = [];
        public Dictionary<int, string> NumberedNames { get; } = [];
        public Dictionary<TestDictionaryKey, string> EnumNames { get; } = [];

        public ObservableImmutableDictionary<string, TestItem> ReadOnlyItems { get; } = new(
        [
            new KeyValuePair<string, TestItem>("existing", new TestItem { Name = "old" })
        ]);

        public IReadOnlyList<int> WritableReadOnlyNumbers { get; set; } = new ReadOnlyCollection<int>(new List<int> { 9 });
        public IReadOnlyList<int> GetterOnlyReadOnlyNumbers { get; } = new ReadOnlyCollection<int>(new List<int> { 9 });
        public int Count { get; set; }
        public SerializableColor Color { get; set; }
        public TestSection? NullableSection { get; set; } = new();
        public TestInitItem? CreatedInit { get; set; }

        [SettingsUnknownMemberHandling(SettingsUnknownMemberHandling.Prune)]
        public TestSection Strict { get; set; } = new();

        public RenamedSection Renamed { get; set; } = new();

        [SettingsSerializedSubtree]
        public SerializedThing Serialized { get; set; } = new() { Value = 42 };
    }

    private sealed class PolymorphicRoot
    {
        public Dictionary<string, ISettingsItem> Dictionary { get; }
        public ObservableCollection<ISettingsItem> List { get; }
        public ISettingsItem[] Array { get; set; }
        public ISettingsItem InterfaceItem { get; set; }
        public AbstractSettingsItem AbstractItem { get; set; }
        public BaseSettingsItem BaseItem { get; set; }
        public ISettingsItem? NullableItem { get; set; }
        public Dictionary<string, McpTransportConfiguration> Transports { get; }
        public ObservableCollection<McpTransportConfiguration> TransportList { get; }
        public McpTransportConfiguration Transport { get; set; }

        [JsonIgnore]
        public Guid Ignored { get; set; }

        public PolymorphicRoot(DerivedSettingsItem item)
        {
            Dictionary = new Dictionary<string, ISettingsItem> { ["provider:key"] = item };
            List = [item];
            Array = [item];
            InterfaceItem = item;
            AbstractItem = item;
            BaseItem = item;
            Transport = new StdioMcpTransportConfiguration { Name = "test transport", Command = "original" };
            Transports = new Dictionary<string, McpTransportConfiguration> { ["stdio"] = Transport };
            TransportList = [Transport];
        }
    }

    private interface ISettingsItem;

    private abstract class AbstractSettingsItem;

    private class BaseSettingsItem : AbstractSettingsItem;

    private sealed class DerivedSettingsItem : BaseSettingsItem, ISettingsItem
    {
        [JsonPropertyName("api_key")]
        public Guid Id { get; set; }
    }

    private sealed class TestSection
    {
        public string? Name { get; set; }
    }

    private sealed class RenamedSection
    {
        [JsonPropertyName("json_name")]
        public string? Name { get; set; }
    }

    private sealed class TestItem
    {
        public string? Name { get; set; }
    }

    private sealed class TestInitItem
    {
        public Guid Id { get; init; } = Guid.CreateVersion7();
        public string RequiredName { get; init; } = "required-default";
        public string? OptionalName { get; init; } = "optional-default";
        public string? Name { get; set; }
    }

    private enum TestDictionaryKey
    {
        First,
        Second
    }

    private sealed class SerializedThing
    {
        public int Value { get; set; }
    }

    [SettingsUnknownMemberHandling(SettingsUnknownMemberHandling.Prune)]
    private sealed class PrunableRoot : ObservableObject
    {
        public int Value
        {
            get;
            set => SetProperty(ref field, value);
        }
    }

    /// <summary>
    /// Tracks root-container ownership without opening a database when no prompt text needs migration.
    /// </summary>
    private sealed class TrackingPromptDbContextFactory : IDbContextFactory<PromptDbContext>, IDisposable
    {
        /// <summary>
        /// Gets whether the owning container has released the factory.
        /// </summary>
        public bool IsDisposed { get; private set; }

        /// <inheritdoc />
        public PromptDbContext CreateDbContext() => throw new InvalidOperationException("No prompt data requires a database.");

        /// <inheritdoc />
        public void Dispose() => IsDisposed = true;
    }

    private sealed class TempSettingsFile : IDisposable
    {
        private readonly TempDirectory _directory;

        public TempSettingsFile(string json)
        {
            _directory = new TempDirectory();
            Path = System.IO.Path.Combine(_directory.Path, "settings.json");
            File.WriteAllText(Path, json);
        }

        public string Path { get; }

        public void Dispose() => _directory.Dispose();
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Everywhere.Core.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, true);
            }
        }
    }
}
