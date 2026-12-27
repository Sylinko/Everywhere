using System.Net;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Everywhere.AI;
using Everywhere.Authentication;
using Everywhere.Cloud;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Configuration.Engine;
using Everywhere.Configuration.Migrations;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.Modding.Abstractions;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Everywhere.Core.Tests.AI;

public sealed class AssistantExtensionPointsTests
{
    [Test]
    public void Migration_20261204120000_ConvertsFlatApiKeysToPolymorphicAuthentication_WithoutModsLoaded()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            var keyId = Guid.CreateVersion7();
            var systemKeyId = Guid.CreateVersion7();
            var selectionKeyId = Guid.CreateVersion7();

            File.WriteAllText(
                tempFile,
                $$"""
                {
                  "Version": "0.9.1-canary.20261201.31",
                  "Model": {
                    "CustomAssistants": [
                      {
                        "Name": "Official",
                        "Configuration": { "$type": "official", "ModelId": "gpt-5", "ApiKey": "{{keyId}}" }
                      },
                      {
                        "Name": "PresetOpenAI",
                        "Configuration": { "$type": "preset", "ProviderId": "openai", "Schema": "OpenAI", "ModelId": "gpt-4o", "ApiKey": "{{keyId}}" }
                      },
                      {
                        "Name": "PresetEmptyOpenAI",
                        "Configuration": { "$type": "preset", "ProviderId": "openai", "Schema": "OpenAI", "ModelId": "gpt-4o", "ApiKey": "" }
                      },
                      {
                        "Name": "OllamaLocal",
                        "Configuration": { "$type": "advanced", "Schema": "Ollama", "Endpoint": "http://localhost:11434", "ModelId": "llama3", "ApiKey": "{{keyId}}" }
                      },
                      {
                        "Name": "AdvancedEmpty",
                        "Configuration": { "$type": "advanced", "Schema": "OpenAI", "Endpoint": "https://api.example.invalid/v1", "ModelId": "gpt-4o", "ApiKey": "" }
                      },
                      {
                        "Name": "ExternalMod",
                        "Configuration": {
                          "$type": "preset",
                          "ProviderId": "everywhere.openai-oauth",
                          "Schema": "OpenAIResponses",
                          "ModelId": "gpt-5.3-codex",
                          "Authentication": {
                            "$type": "external",
                            "ProviderId": "everywhere.openai-oauth",
                            "AccountId": "acct_123",
                            "AccountDisplayName": "user@example.invalid",
                            "Parameters": { "plan": "plus" }
                          }
                        }
                      }
                    ]
                  },
                  "SystemAssistant": {
                    "TitleGeneration": {
                      "$type": "manual",
                      "Assistant": {
                        "Configuration": { "$type": "advanced", "Schema": "OpenAI", "Endpoint": "https://api.example.invalid/v1", "ModelId": "gpt-4o-mini", "ApiKey": "{{systemKeyId}}" }
                      }
                    }
                  },
                  "TextSelection": {
                    "Assistant": {
                      "$type": "manual",
                      "Assistant": {
                        "Configuration": { "$type": "advanced", "Schema": "OpenAI", "Endpoint": "https://api.example.invalid/v1", "ModelId": "gpt-4o-mini", "ApiKey": "{{selectionKeyId}}" }
                      }
                    }
                  }
                }
                """);

            var services = Substitute.For<IServiceProvider>();
            using var migrationProvider = new ServiceCollection()
                .AddSettingsMigration<_20261204120000_0_9_1_canary_20261204_32>()
                .BuildServiceProvider();
            var migrator = new SettingsMigrator(
                tempFile,
                migrationProvider,
                NullLogger.Instance,
                root =>
                {
                    var binder = new SettingsPatchBinder();
                    binder.Patch(root, new Settings(services));
                    Assert.That(binder.Diagnostics.Where(static d => d.Severity >= SettingsEngineDiagnosticSeverity.Error), Is.Empty);
                });

            migrator.Migrate();

            var migratedRoot = JsonNode.Parse(File.ReadAllText(tempFile))!.AsObject();
            var settings = new Settings(services);
            new SettingsPatchBinder().Patch(migratedRoot, settings);

            using (Assert.EnterMultipleScope())
            {
                var officialNode = migratedRoot["Model"]!["CustomAssistants"]![0]!["Configuration"]!.AsObject();
                Assert.That(settings.Model.CustomAssistants[0].Configuration, Is.TypeOf<OfficialAssistantConfiguration>());
                Assert.That(officialNode.ContainsKey("ApiKey"), Is.False);
                Assert.That(officialNode.ContainsKey("Authentication"), Is.False);

                var presetOpenAi = (UserAssistantConfiguration)settings.Model.CustomAssistants[1].Configuration;
                Assert.That(presetOpenAi.Authentication, Is.TypeOf<ApiKeyAuthentication>());
                Assert.That(presetOpenAi.GetApiKeyId(), Is.EqualTo(keyId));

                var presetEmptyOpenAi = (UserAssistantConfiguration)settings.Model.CustomAssistants[2].Configuration;
                Assert.That(presetEmptyOpenAi.Authentication, Is.TypeOf<ApiKeyAuthentication>());
                Assert.That(presetEmptyOpenAi.GetApiKeyId(), Is.EqualTo(Guid.Empty));

                var ollamaLocal = (UserAssistantConfiguration)settings.Model.CustomAssistants[3].Configuration;
                Assert.That(ollamaLocal.Authentication, Is.TypeOf<NoAuthentication>());

                var advancedEmpty = (UserAssistantConfiguration)settings.Model.CustomAssistants[4].Configuration;
                Assert.That(advancedEmpty.Authentication, Is.TypeOf<NoAuthentication>());

                var external = ((UserAssistantConfiguration)settings.Model.CustomAssistants[5].Configuration).Authentication as ExternalAuthentication;
                Assert.That(external, Is.Not.Null);
                Assert.That(external!.ProviderId, Is.EqualTo("everywhere.openai-oauth"));
                Assert.That(external.AccountId, Is.EqualTo("acct_123"));
                Assert.That(external.AccountDisplayName, Is.EqualTo("user@example.invalid"));
                Assert.That(external.Parameters?["plan"]?.GetValue<string>(), Is.EqualTo("plus"));

                var manualTitle = (ManualHybridAssistant)settings.SystemAssistant.TitleGeneration;
                Assert.That(((UserAssistantConfiguration)manualTitle.Assistant.Configuration).GetApiKeyId(), Is.EqualTo(systemKeyId));

                var manualSelection = (ManualHybridAssistant)settings.TextSelection.Assistant;
                Assert.That(((UserAssistantConfiguration)manualSelection.Assistant.Configuration).GetApiKeyId(), Is.EqualTo(selectionKeyId));
            }
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Test]
    public void AssistantSnapshotMapper_DeepCopiesExternalAuthenticationParametersAndDrafts()
    {
        var original = new PresetAssistantConfiguration
        {
            ProviderId = "everywhere.openai-oauth",
            Schema = ModelProviderSchema.OpenAIResponses,
            ModelId = "gpt-5",
            Authentication = new ExternalAuthentication
            {
                ProviderId = "everywhere.openai-oauth",
                AccountId = "acct_1",
                AccountDisplayName = "User",
                Parameters = new JsonObject { ["workspace"] = "ws_1" }
            }
        };

        var copy = (PresetAssistantConfiguration)AssistantSnapshotMapper.Copy(original);
        var copyAuth = (ExternalAuthentication)copy.Authentication;
        copyAuth.Parameters!["workspace"] = "ws_changed";
        copyAuth.AccountId = "acct_changed";

        var origAuth = (ExternalAuthentication)original.Authentication;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(origAuth.AccountId, Is.EqualTo("acct_1"));
            Assert.That(origAuth.Parameters?["workspace"]?.GetValue<string>(), Is.EqualTo("ws_1"));
        }

        var keyId = Guid.CreateVersion7();
        original.SelectApiKeyAuthentication(keyId);
        original.SelectExternalAuthentication("everywhere.openai-oauth");
        Assert.That(((ExternalAuthentication)original.Authentication).AccountId, Is.EqualTo("acct_1"));
        original.SelectApiKeyAuthentication();
        Assert.That(original.GetApiKeyId(), Is.EqualTo(keyId));
    }

    [Test]
    public async Task AssistantCatalog_AndModelAvailability_TrackAccountCatalogFusionAndLifecycle()
    {
        var baseModel = new ModelDefinitionTemplate
        {
            ModelId = "gpt-5.4",
            Name = "GPT-5.4 (models.dev)",
            IsDefault = true,
            SupportsToolCall = true,
            InputModalities = Modalities.Text | Modalities.Image,
            OutputModalities = Modalities.Text,
            ContextLimit = 1_050_000,
            OutputLimit = 128_000,
            ReasoningEffortValues = ["low", "medium", "high"]
        };
        var openAiTemplate = PresetModelTemplates.Providers.Single(static p => p.Id == "openai");
        var preset = Substitute.For<IPresetModelProvider>();
        preset.Catalog.Returns(new PresetModelCatalog(
            [new PresetModelProviderCatalog(
                openAiTemplate,
                ModelCatalogSnapshot<PresetModelDefinition, string>.Create(
                    [KeyValuePair.Create(
                        "gpt-5.4",
                        PresetModelCatalogMapping.MaterializeDefinition(openAiTemplate, new PresetCatalogModelEntry(baseModel)))]),
                PresetModelSourceStatus.Available,
                new HashSet<string>(["gpt-5.4"], StringComparer.Ordinal))],
            isValidated: true));
        var official = Substitute.For<IOfficialModelProvider>();
        official.Catalog.Returns(OfficialModelCatalog.Empty);

        var authRegistry = new AuthenticationProviderRegistry();
        var catalog = new AssistantCatalog(preset, official, authRegistry);

        var config = new PresetAssistantConfiguration
        {
            ProviderId = "openai",
            ModelId = "gpt-5.4",
            Schema = ModelProviderSchema.OpenAIResponses,
            Authentication = new ExternalAuthentication
            {
                ProviderId = "acme.oauth",
                AccountId = "acct_1",
                AccountDisplayName = "Alice"
            }
        };

        using var observation = catalog.ObserveAvailability(config);
        Assert.That(observation.Value.Kind, Is.EqualTo(ModelAvailabilityKind.ProviderUnavailable));

        var context = Substitute.For<IModContext>();
        context.ModId.Returns("acme.oauth");
        context.Stopping.Returns(CancellationToken.None);

        var accountState = new AccountModelCatalogState(
            [
                new AccountModelCatalogEntry("gpt-5.4", "GPT-5.4", new ModelDefinitionTemplate
                {
                    ModelId = "gpt-5.4",
                    Name = "GPT-5.4",
                    SupportsToolCall = false,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 32_000,
                    OutputLimit = 4_096
                }),
                new AccountModelCatalogEntry("gpt-5.3-codex", "GPT-5.3 Codex", new ModelDefinitionTemplate
                {
                    ModelId = "gpt-5.3-codex",
                    Name = "GPT-5.3 Codex",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 64_000,
                    OutputLimit = 16_384
                })
            ],
            IsAuthoritative: true,
            IsSignInRequired: false);

        var authProvider = Substitute.For<IAuthenticationProvider, IAccountModelCatalogProvider>();
        authProvider.Id.Returns("acme.oauth");
        authProvider.SupportsEndpoint(ModelProviderSchema.OpenAIResponses, Arg.Any<string?>()).Returns(true);
        authProvider.SupportsCustomRequestHeaders.Returns(false);
        authProvider.SupportsSamplingParameters.Returns(false);
        var accountCatalog = (IAccountModelCatalogProvider)authProvider;
        accountCatalog.GetCatalog("acct_1").Returns(_ => accountState);

        await using var reg = authRegistry.Register(context, authProvider);
        Assert.Throws<InvalidOperationException>(() => authRegistry.Register(context, authProvider));
        Assert.That(observation.Value.Kind, Is.EqualTo(ModelAvailabilityKind.Available));

        // Account catalog entry present in models.dev inherits full models.dev metadata.
        Assert.That(catalog.Synchronize(config), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(config.ContextLimit, Is.EqualTo(1_050_000));
            Assert.That(config.OutputLimit, Is.EqualTo(128_000));
            Assert.That(config.InputModalities, Is.EqualTo(Modalities.Text | Modalities.Image));
            Assert.That(config.SupportsCustomRequestHeaders, Is.False);
            Assert.That(config.SupportsSamplingParameters, Is.False);
        }

        // Unlisted account-specific models keep their fallback template metadata.
        config.ModelId = "gpt-5.3-codex";
        Assert.That(catalog.Synchronize(config), Is.True);
        Assert.That(config.ContextLimit, Is.EqualTo(64_000));

        accountState = new AccountModelCatalogState([], IsAuthoritative: false, IsSignInRequired: true);
        accountCatalog.CatalogChanged += Raise.Event<EventHandler>(accountCatalog, EventArgs.Empty);
        Assert.That(observation.Value.Kind, Is.EqualTo(ModelAvailabilityKind.SignInRequired));

        await reg.DisposeAsync();
        Assert.That(observation.Value.Kind, Is.EqualTo(ModelAvailabilityKind.ProviderUnavailable));
    }

    [Test]
    public void SettingsExtensions_FindAndClearExternalAccountReferences()
    {
        var settings = new Settings(Substitute.For<IServiceProvider>());
        var custom = new CustomAssistant
        {
            Name = "Codex",
            Configuration = new PresetAssistantConfiguration
            {
                ProviderId = "everywhere.openai-oauth",
                Authentication = new ExternalAuthentication
                {
                    ProviderId = "everywhere.openai-oauth",
                    AccountId = "acct_target",
                    AccountDisplayName = "user@example.invalid"
                }
            }
        };
        settings.Model.CustomAssistants.Add(custom);
        settings.SystemAssistant.Subagent = new ManualHybridAssistant
        {
            Assistant = new Assistant
            {
                Configuration = new AdvancedAssistantConfiguration
                {
                    Authentication = new ExternalAuthentication
                    {
                        ProviderId = "everywhere.openai-oauth",
                        AccountId = "acct_target"
                    }
                }
            }
        };

        var refs = settings.FindExternalAccountReferences("everywhere.openai-oauth", "acct_target");
        Assert.That(refs, Has.Count.EqualTo(2));

        settings.ClearExternalAccountReferences("everywhere.openai-oauth", "acct_target");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(settings.FindExternalAccountReferences("everywhere.openai-oauth", "acct_target"), Is.Empty);
            var clearedExt = (ExternalAuthentication)((UserAssistantConfiguration)custom.Configuration).Authentication;
            Assert.That(clearedExt.AccountId, Is.Empty);
            Assert.That(clearedExt.AccountDisplayName, Is.Null);
        }
    }

    [Test]
    public async Task ModelSessionFactory_RoutesPresetExternalAuth_AndEnforcesEndpointAndCapabilityPolicies()
    {
        var httpFactory = Substitute.For<IHttpClientFactory>();
        var authRegistry = new AuthenticationProviderRegistry();
        var captureHandler = new CapturingResponsesSseHandler();
        var handlerFactory = Substitute.For<IAuthenticationHttpHandlerFactory>();
        handlerFactory.CreateHandler(Arg.Any<bool>(), Arg.Any<bool>())
            .Returns(_ => captureHandler);

        var factory = new ModelSessionFactory(httpFactory, NullLoggerFactory.Instance, authRegistry, handlerFactory);

        var assistant = new CustomAssistant
        {
            Configuration = new PresetAssistantConfiguration
            {
                ProviderId = "openai",
                Endpoint = "https://api.openai.com/v1",
                ModelId = "gpt-5.4",
                Schema = ModelProviderSchema.OpenAIResponses,
                Authentication = new ExternalAuthentication
                {
                    ProviderId = "acme.oauth",
                    AccountId = "acct_1"
                }
            }
        };
        assistant.RequestHeaders.Add(new ObservableKeyValuePair<string, string>("X-Custom-Tenant", "acme"));
        assistant.OpenAIResponsesOptions.Temperature = "0.7";
        assistant.OpenAIResponsesOptions.TopP = "0.95";

        Assert.Throws<HandledChatException.InvalidConfiguration>(() => factory.Create(assistant));

        var modContext = Substitute.For<IModContext>();
        modContext.ModId.Returns("acme.oauth");
        modContext.Stopping.Returns(CancellationToken.None);

        var authProvider = Substitute.For<IAuthenticationProvider>();
        authProvider.Id.Returns("acme.oauth");
        authProvider.SupportsCustomRequestHeaders.Returns(false);
        authProvider.SupportsSamplingParameters.Returns(false);
        authProvider.SupportsEndpoint(ModelProviderSchema.OpenAIResponses, "https://api.openai.com/v1").Returns(true);
        authProvider.SupportsEndpoint(ModelProviderSchema.OpenAIResponses, "https://untrusted.example.invalid/v1").Returns(false);
        authProvider.CreateHttpHandler(Arg.Any<ExternalAuthentication>(), Arg.Any<HttpMessageHandler>())
            .Returns(call => new DelegatingAuthSpyHandler(
                call.ArgAt<HttpMessageHandler>(1),
                request => request.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "ext-oauth-token")));
        await using var _ = authRegistry.Register(modContext, authProvider);

        using (var created = factory.Create(assistant))
        {
            Assert.That(created, Is.TypeOf<OpenAIResponsesModelSession>());
            await foreach (var _chunk in created.StreamRequestAsync(
                               [new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, "hi")],
                               created.CreateChatOptions(),
                               new ChatRequestOptions(0),
                               CancellationToken.None))
            {
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(captureHandler.LastAuthorizationHeader, Is.EqualTo("Bearer ext-oauth-token"));
            Assert.That(captureHandler.LastCustomTenantHeader, Is.Null);
            Assert.That(captureHandler.LastRequestBody?["temperature"], Is.Null);
            Assert.That(captureHandler.LastRequestBody?["top_p"], Is.Null);
        }

        var untrustedAdvanced = new CustomAssistant
        {
            Configuration = new AdvancedAssistantConfiguration
            {
                Endpoint = "https://untrusted.example.invalid/v1",
                Schema = ModelProviderSchema.OpenAIResponses,
                ModelId = "gpt-5",
                Authentication = new ExternalAuthentication
                {
                    ProviderId = "acme.oauth",
                    AccountId = "acct_1"
                }
            }
        };

        Assert.Throws<HandledChatException.InvalidConfiguration>(() => factory.Create(untrustedAdvanced));

        // When SupportsCustomRequestHeaders=true, custom headers pass through while Authorization cannot override external auth.
        string? authHeaderSeenBeforeAuthProvider = null;
        string[]? customHeaderSeenBeforeAuthProvider = null;
        var passthroughProvider = Substitute.For<IAuthenticationProvider>();
        passthroughProvider.Id.Returns("acme.headers");
        passthroughProvider.SupportsCustomRequestHeaders.Returns(true);
        passthroughProvider.SupportsEndpoint(ModelProviderSchema.OpenAIResponses, Arg.Any<string?>()).Returns(true);
        passthroughProvider.CreateHttpHandler(Arg.Any<ExternalAuthentication>(), Arg.Any<HttpMessageHandler>())
            .Returns(call => new DelegatingAuthSpyHandler(
                call.ArgAt<HttpMessageHandler>(1),
                request =>
                {
                    authHeaderSeenBeforeAuthProvider = request.Headers.Authorization?.ToString();
                    customHeaderSeenBeforeAuthProvider = request.Headers.TryGetValues("X-Custom-Tenant", out var values)
                        ? values.ToArray()
                        : null;
                    request.Headers.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "ext-passthrough-token");
                }));
        await using var passthroughReg = authRegistry.Register(modContext, passthroughProvider);

        var passthroughAssistant = new CustomAssistant
        {
            Configuration = new AdvancedAssistantConfiguration
            {
                Endpoint = "https://api.example.invalid/v1",
                Schema = ModelProviderSchema.OpenAIResponses,
                ModelId = "gpt-5.4",
                Authentication = new ExternalAuthentication
                {
                    ProviderId = "acme.headers",
                    AccountId = "acct_1"
                }
            }
        };
        passthroughAssistant.RequestHeaders.Add(new ObservableKeyValuePair<string, string>("Authorization", "Bearer custom-override"));
        passthroughAssistant.RequestHeaders.Add(new ObservableKeyValuePair<string, string>("X-Custom-Tenant", "acme"));

        using var passthroughSession = factory.Create(passthroughAssistant);
        await foreach (var _chunk in passthroughSession.StreamRequestAsync(
                           [new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, "hi")],
                           passthroughSession.CreateChatOptions(),
                           new ChatRequestOptions(0),
                           CancellationToken.None))
        {
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(authHeaderSeenBeforeAuthProvider, Is.EqualTo("Bearer NO_API_KEY"));
            Assert.That(customHeaderSeenBeforeAuthProvider, Is.EqualTo(new[] { "acme" }));
            Assert.That(captureHandler.LastAuthorizationHeader, Is.EqualTo("Bearer ext-passthrough-token"));
            Assert.That(captureHandler.LastCustomTenantHeader, Is.EqualTo(new[] { "acme" }));
        }
    }

    [AvaloniaTest]
    public async Task HostExtensionControls_ReflectDynamicProvidersAndPreserveUnloadedReferences()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(services);
        var authRegistry = new AuthenticationProviderRegistry();

        var modContext = Substitute.For<IModContext>();
        modContext.ModId.Returns("acme.auth");
        modContext.Stopping.Returns(CancellationToken.None);

        var accounts = new List<AuthenticationAccountInfo>
        {
            new("acct_1", "Alice", "alice@example.com", AuthenticationAccountStatus.Connected),
            new("acct_2", "Bob", "bob@example.com", AuthenticationAccountStatus.SignInRequired)
        };
        var authProvider = Substitute.For<IAuthenticationProvider>();
        authProvider.Id.Returns("acme.auth");
        authProvider.DisplayNameKey.Returns(new DirectLocaleKey("Acme OAuth"));
        authProvider.ListAccounts().Returns(_ => accounts);
        authProvider.SupportsEndpoint(ModelProviderSchema.OpenAIResponses, Arg.Any<string?>()).Returns(true);

        var config = new PresetAssistantConfiguration
        {
            ProviderId = "openai",
            Endpoint = "https://api.openai.com/v1",
            Schema = ModelProviderSchema.OpenAIResponses,
            Authentication = new ExternalAuthentication
            {
                ProviderId = "acme.auth",
                AccountId = "acct_1",
                AccountDisplayName = "Alice"
            }
        };

        var accountBox = new AuthenticationAccountComboBox(authRegistry, settings)
        {
            ProviderId = "acme.auth",
            SelectedAccountId = "acct_1",
            SelectedAccountDisplayName = "Alice"
        };
        var presetEditor = new AssistantAuthenticationEditor(config, settings, authRegistry);
        var manageForm = new ManageAuthenticationAccountsForm(authRegistry, settings)
        {
            ProviderId = "acme.auth"
        };

        var window = new Window
        {
            Content = new StackPanel
            {
                Children = { accountBox, presetEditor, manageForm }
            }
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        try
        {
            // While mod is unloaded, persisted references remain preserved as unavailable fallback items.
            Assert.That(accountBox.IsProviderAvailable, Is.False);
            Assert.That(accountBox.Items.Single().Id, Is.EqualTo("acct_1"));
            Assert.That(accountBox.Items.Single().IsUnavailableFallback, Is.True);
            Assert.That(manageForm.IsProviderAvailable, Is.False);
            Assert.That(presetEditor.ShowMethodSelector, Is.True);
            Assert.That(presetEditor.Choices.Count, Is.EqualTo(2));
            Assert.That(presetEditor.Choices.Any(c => c.Kind == AssistantAuthenticationKind.None), Is.False);

            // Registering auth provider dynamically updates UI controls without losing selections.
            var authReg = authRegistry.Register(modContext, authProvider);
            Dispatcher.UIThread.RunJobs();

            Assert.That(accountBox.IsProviderAvailable, Is.True);
            Assert.That(accountBox.Items.Count, Is.EqualTo(2));
            Assert.That(accountBox.SelectedItem?.Id, Is.EqualTo("acct_1"));
            Assert.That(manageForm.IsProviderAvailable, Is.True);
            Assert.That(manageForm.Accounts.Count, Is.EqualTo(2));
            Assert.That(presetEditor.ShowMethodSelector, Is.True);
            Assert.That(presetEditor.ActiveCredentialControl, Is.TypeOf<AuthenticationAccountComboBox>());

            // Switching configuration to a preset with only one method hides method selector.
            config.ProviderId = "deepseek";
            config.Schema = ModelProviderSchema.OpenAI;
            config.Endpoint = "https://api.deepseek.com";
            config.Authentication = new NoAuthentication();
            Dispatcher.UIThread.RunJobs();

            Assert.That(presetEditor.ShowMethodSelector, Is.False);
            Assert.That(presetEditor.SingleMethodControl, Is.TypeOf<ApiKeyComboBox>());

            // Switching configuration to Advanced with multiple auth methods displays None + API key + External.
            var advanced = new AdvancedAssistantConfiguration
            {
                Schema = ModelProviderSchema.OpenAIResponses,
                Endpoint = "https://api.example.invalid/v1"
            };
            var advEditor = new AssistantAuthenticationEditor(advanced, settings, authRegistry);
            ((StackPanel)window.Content).Children.Add(advEditor);
            Dispatcher.UIThread.RunJobs();

            Assert.That(advEditor.ShowMethodSelector, Is.True);
            Assert.That(advEditor.Choices.Count, Is.EqualTo(3));

            await authReg.DisposeAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.That(accountBox.IsProviderAvailable, Is.False);
            Assert.That(accountBox.SelectedAccountId, Is.EqualTo("acct_1"));

            // In Preset mode without registered external providers, None is hidden and credential controls follow template HasAuthentication.
            config.ProviderId = "openai";
            config.Schema = ModelProviderSchema.OpenAIResponses;
            config.Endpoint = "https://api.openai.com/v1";
            config.Authentication = new NoAuthentication();
            Dispatcher.UIThread.RunJobs();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(config.HasAuthentication, Is.True);
                Assert.That(presetEditor.ShowMethodSelector, Is.False);
                Assert.That(presetEditor.SingleMethodControl, Is.TypeOf<ApiKeyComboBox>());
                Assert.That(presetEditor.ActiveCredentialControl, Is.Null);
            }

            config.ProviderId = "ollama";
            config.Schema = ModelProviderSchema.Ollama;
            Dispatcher.UIThread.RunJobs();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(config.HasAuthentication, Is.False);
                Assert.That(presetEditor.ActiveCredentialControl, Is.Null);
                Assert.That(presetEditor.SingleMethodControl, Is.Null);
            }
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class DelegatingAuthSpyHandler(
        HttpMessageHandler innerHandler,
        Action<HttpRequestMessage> onSend) : DelegatingHandler(innerHandler)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onSend(request);
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class CapturingResponsesSseHandler : HttpMessageHandler
    {
        public string? LastAuthorizationHeader { get; private set; }
        public string[]? LastCustomTenantHeader { get; private set; }
        public JsonObject? LastRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastAuthorizationHeader = request.Headers.Authorization?.ToString();
            LastCustomTenantHeader = request.Headers.TryGetValues("X-Custom-Tenant", out var values)
                ? values.ToArray()
                : null;
            var bodyText = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            LastRequestBody = string.IsNullOrWhiteSpace(bodyText) ? null : JsonNode.Parse(bodyText)?.AsObject();
            const string sse =
                "event: response.created\n" +
                "data: {\"type\":\"response.created\",\"sequence_number\":0,\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"created_at\":1,\"status\":\"in_progress\",\"model\":\"gpt-5.4\",\"output\":[]}}\n\n" +
                "event: response.output_text.delta\n" +
                "data: {\"type\":\"response.output_text.delta\",\"sequence_number\":1,\"item_id\":\"msg_1\",\"output_index\":0,\"content_index\":0,\"delta\":\"ok\"}\n\n" +
                "event: response.output_item.done\n" +
                "data: {\"type\":\"response.output_item.done\",\"sequence_number\":2,\"output_index\":0,\"item\":{\"id\":\"msg_1\",\"type\":\"message\",\"status\":\"completed\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"ok\",\"annotations\":[]}]}}\n\n" +
                "event: response.completed\n" +
                "data: {\"type\":\"response.completed\",\"sequence_number\":3,\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"created_at\":1,\"status\":\"completed\",\"model\":\"gpt-5.4\",\"output\":[]}}\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, System.Text.Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
