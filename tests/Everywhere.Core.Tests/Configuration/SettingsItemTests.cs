using Avalonia;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Everywhere.AI;
using Everywhere.Authentication;
using Everywhere.Configuration;
using Everywhere.I18N;
using Everywhere.Modding.Abstractions;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using LocaleKey = Everywhere.Core.I18N.LocaleKey;
using NSubstitute;

namespace Everywhere.Core.Tests.Configuration;

public sealed class SettingsItemTests
{
    [Test, SetCulture("de-DE")]
    public void ValueText_WhenEditingDouble_UsesLocalNumberFormat()
    {
        var item = new SettingsDoubleItem { MaxValue = 2000, Step = 0.1 };

        item.ValueText = "1.234,5";

        Assert.That(item.Value, Is.EqualTo(1234.5));
        Assert.That(item.ValueText, Is.EqualTo("1234,5"));
    }

    [Test]
    public void IsExpandable_DoesNotOverrideExplicitCollapsedState()
    {
        var item = new EmptySettingsTemplatedItem
        {
            IsExpanded = false
        };

        item.IsExpandable = true;

        Assert.That(item.IsExpanded, Is.False);
    }

    [Test]
    public void IsExpandable_WhenDisabledCollapsesItem()
    {
        var item = new EmptySettingsTemplatedItem
        {
            IsExpanded = true
        };

        item.IsExpandable = true;
        item.IsExpandable = false;

        Assert.That(item.IsExpanded, Is.False);
    }

    [Test]
    public void MetadataProperties_RaiseAvaloniaPropertyChanges()
    {
        var item = new EmptySettingsTemplatedItem();
        var changed = new HashSet<AvaloniaProperty>();
        item.PropertyChanged += (_, e) => changed.Add(e.Property);

        item.HeaderKey = new DynamicLocaleKey(LocaleKey.Assistant_ApiKey_Header);
        item.DescriptionKey = new DynamicLocaleKey(LocaleKey.Assistant_ApiKey_Description);
        item.DocumentTextKey = new DynamicLocaleKey(LocaleKey.Common_ClickToGet);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changed, Does.Contain(SettingsItem.HeaderKeyProperty));
            Assert.That(changed, Does.Contain(SettingsItem.DescriptionKeyProperty));
            Assert.That(changed, Does.Contain(SettingsItem.DocumentTextKeyProperty));
            Assert.That(item.HeaderKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.Assistant_ApiKey_Header)));
            Assert.That(item.DocumentTextKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.Common_ClickToGet)));
        }
    }

    [AvaloniaTest]
    public async Task AssistantAuthenticationEditor_SynchronizesOwnerSettingsItemBetweenSingleAndMultiMethod()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(services);
        var authRegistry = new AuthenticationProviderRegistry();
        var config = new PresetAssistantConfiguration
        {
            ProviderId = "openai",
            Endpoint = "https://api.openai.com/v1",
            Schema = ModelProviderSchema.OpenAIResponses,
            Authentication = new ApiKeyAuthentication()
        };
        var ownerItem = new EmptySettingsTemplatedItem();
        var editor = new AssistantAuthenticationEditor(config, settings, authRegistry);
        editor.AttachSettingsItem(ownerItem);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.ShowMethodSelector, Is.False);
            Assert.That(ownerItem.HeaderKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.Assistant_ApiKey_Header)));
            Assert.That(ownerItem.DescriptionKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.Assistant_ApiKey_Description)));
            Assert.That(ownerItem.DocumentUrl, Is.EqualTo("https://platform.openai.com/api-keys"));
            Assert.That(ownerItem.DocumentTextKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.Common_ClickToGet)));
            Assert.That(editor.ApiKeyDocumentUrl, Is.Null);
        }

        var modContext = Substitute.For<IModContext>();
        modContext.ModId.Returns("acme.auth");
        modContext.Stopping.Returns(CancellationToken.None);

        var authProvider = Substitute.For<IAuthenticationProvider>();
        authProvider.Id.Returns("acme.auth");
        authProvider.DisplayNameKey.Returns(new DirectLocaleKey("Acme OAuth"));
        authProvider.ListAccounts().Returns([]);
        authProvider.SupportsEndpoint(ModelProviderSchema.OpenAIResponses, Arg.Any<string?>()).Returns(true);

        var window = new Avalonia.Controls.Window { Content = editor };
        window.Show();
        try
        {
            var registration = authRegistry.Register(modContext, authProvider);
            Dispatcher.UIThread.RunJobs();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(editor.ShowMethodSelector, Is.True);
                Assert.That(ownerItem.HeaderKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.Assistant_Authentication_Header)));
                Assert.That(ownerItem.DescriptionKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.Assistant_Authentication_Description)));
                Assert.That(ownerItem.DocumentUrl, Is.Null);
                Assert.That(ownerItem.DocumentTextKey, Is.Null);
                Assert.That(editor.ApiKeyDocumentUrl, Is.EqualTo("https://platform.openai.com/api-keys"));
            }

            config.SelectExternalAuthentication("acme.auth");
            Dispatcher.UIThread.RunJobs();
            Assert.That(editor.ApiKeyDocumentUrl, Is.Null);

            await registration.DisposeAsync();
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            editor.AttachSettingsItem(null);
            window.Close();
        }
    }

    [AvaloniaTest]
    public void AssistantAuthenticationEditor_AdvancedNoAuthentication_KeepsAuthenticationHeaderWithoutApiKeyLink()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(services);
        var authRegistry = new AuthenticationProviderRegistry();
        var advanced = new AdvancedAssistantConfiguration
        {
            Schema = ModelProviderSchema.Ollama,
            Endpoint = "http://localhost:11434/v1",
            Authentication = new NoAuthentication()
        };
        var ownerItem = new EmptySettingsTemplatedItem();
        var editor = new AssistantAuthenticationEditor(advanced, settings, authRegistry);
        editor.AttachSettingsItem(ownerItem);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ownerItem.HeaderKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.Assistant_Authentication_Header)));
            Assert.That(ownerItem.DescriptionKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.Assistant_Authentication_Description)));
            Assert.That(ownerItem.DocumentUrl, Is.Null);
            Assert.That(ownerItem.DocumentTextKey, Is.Null);
            Assert.That(editor.ApiKeyDocumentUrl, Is.Null);
        }

        editor.AttachSettingsItem(null);
    }

    [Test]
    public void WebSearchEngineSettings_ExposeOfficialWebsiteAndApiKeyLinks()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(services);
        var webSettings = settings.Plugin.WebSearchEngine;
        var registry = new WebSearchEngineRegistry(settings);
        using var selection = new WebSearchEngineSelection(webSettings, registry);

        var selectedProviderItem = FlattenSettingsItems(selection.SettingsItems)
            .Single(static item => item.HeaderKey is DynamicLocaleKey { Key: LocaleKey.WebSearchEngineSettings_SelectedProvider_Header });
        Assert.That(selectedProviderItem.DocumentTextKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.Common_OfficialWebsite)));

        var expectedApiKeyUrls = new (string Id, string Url, string HeaderKey)[]
        {
            (WebSearchEngineProviderIds.AnySearch, "https://www.anysearch.com", LocaleKey.WebSearchEngineProvider_ApiKey_Header_Optional),
            (WebSearchEngineProviderIds.Bocha, "https://open.bochaai.com/api-keys", LocaleKey.WebSearchEngineProvider_ApiKey_Header),
            (WebSearchEngineProviderIds.Brave, "https://api-dashboard.search.brave.com/app/keys", LocaleKey.WebSearchEngineProvider_ApiKey_Header),
            (WebSearchEngineProviderIds.Tavily, "https://app.tavily.com/home", LocaleKey.WebSearchEngineProvider_ApiKey_Header)
        };

        using (Assert.EnterMultipleScope())
        {
            foreach (var (id, url, headerKey) in expectedApiKeyUrls)
            {
                var provider = webSettings.Providers[id];
                var apiKeyItem = FlattenSettingsItems(provider.SettingsItems)
                    .Single(item => item.HeaderKey is DynamicLocaleKey key && key.Key == headerKey);
                Assert.That(apiKeyItem.DocumentUrl, Is.EqualTo(url));
                Assert.That(apiKeyItem.DocumentTextKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.Common_ClickToGet)));
            }
        }
    }

    private static List<SettingsItem> FlattenSettingsItems(IEnumerable<SettingsItem> items)
    {
        var result = new List<SettingsItem>();
        foreach (var item in items)
        {
            result.Add(item);
            if (item is SettingsGroupItem { Children: { } children })
            {
                result.AddRange(FlattenSettingsItems(children));
            }
        }

        return result;
    }
}
