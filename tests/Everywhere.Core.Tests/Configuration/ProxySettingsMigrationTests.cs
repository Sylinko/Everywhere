using System.Text.Json.Nodes;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Configuration.Engine;
using Everywhere.Configuration.Migrations;
using Everywhere.Core.I18N;
using Everywhere.I18N;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Everywhere.Core.Tests.Configuration;

public sealed class ProxySettingsMigrationTests
{
    [Test]
    public void CommonSettings_Proxy_IsGroupedUnderNetworkAndNotCategory()
    {
        var provider = Substitute.For<IServiceProvider>();
        var settings = new Settings(provider);

        Assert.That(settings.Common.Proxy, Is.Not.AssignableTo<ISettingsCategory>());

        var networkGroupKey = new DynamicLocaleKey(LocaleKey.CommonSettings_Group_Network);
        var proxyHeaderKey = new DynamicLocaleKey(LocaleKey.CommonSettings_Proxy_Header);
        var networkGroup = settings.Common.SettingsItems
            .OfType<SettingsGroupItem>()
            .FirstOrDefault(group => Equals(group.GroupKey, networkGroupKey));
        var proxyItem = networkGroup?.Children?.FirstOrDefault(item => Equals(item.HeaderKey, proxyHeaderKey));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(networkGroup, Is.Not.Null);
            Assert.That(proxyItem, Is.Not.Null);
            Assert.That(proxyItem?.Children, Is.Not.Null.And.Not.Empty);
            Assert.That(settings.Common.Proxy.Mode, Is.EqualTo(ProxyMode.System));
        }
    }

    [Test]
    public void Migration_20261129180000_MovesTopLevelProxyIntoCommonProxy_AndMapsIsEnabledToProxyMode()
    {
        var customTempFile = Path.GetTempFileName();
        var systemTempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(
                customTempFile,
                """
                {
                  "Version": "0.9.0-canary.20261124.30",
                  "Proxy": {
                    "IsEnabled": true,
                    "Endpoint": "socks5://127.0.0.1:1080",
                    "BypassOnLocal": false,
                    "BypassList": "internal.example",
                    "UseAuthentication": true,
                    "Username": "alice",
                    "Password": "secret"
                  }
                }
                """);
            File.WriteAllText(
                systemTempFile,
                """
                {
                  "Version": "0.9.0-canary.20261124.30",
                  "Proxy": {
                    "IsEnabled": false,
                    "Endpoint": "http://127.0.0.1:8888"
                  }
                }
                """);

            var provider = Substitute.For<IServiceProvider>();
            RunMigrationAndAssertCleanPatch(customTempFile, provider);
            RunMigrationAndAssertCleanPatch(systemTempFile, provider);

            var customRoot = JsonNode.Parse(File.ReadAllText(customTempFile))!.AsObject();
            var customProxy = customRoot["Common"]?["Proxy"]?.AsObject();
            var customSettings = new Settings(provider);
            new SettingsPatchBinder().Patch(customRoot, customSettings);

            var systemRoot = JsonNode.Parse(File.ReadAllText(systemTempFile))!.AsObject();
            var systemProxy = systemRoot["Common"]?["Proxy"]?.AsObject();
            var systemSettings = new Settings(provider);
            new SettingsPatchBinder().Patch(systemRoot, systemSettings);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(customRoot.ContainsKey("Proxy"), Is.False);
                Assert.That(customProxy, Is.Not.Null);
                Assert.That(customProxy?.ContainsKey("IsEnabled"), Is.False);
                Assert.That(customProxy?["Mode"]?.GetValue<string>(), Is.EqualTo("Custom"));
                Assert.That(customSettings.Common.Proxy.Mode, Is.EqualTo(ProxyMode.Custom));
                Assert.That(customSettings.Common.Proxy.IsCustomMode, Is.True);
                Assert.That(customSettings.Common.Proxy.Endpoint, Is.EqualTo("socks5://127.0.0.1:1080"));
                Assert.That(customSettings.Common.Proxy.BypassOnLocal, Is.False);
                Assert.That(customSettings.Common.Proxy.BypassList, Is.EqualTo("internal.example"));
                Assert.That(customSettings.Common.Proxy.UseAuthentication, Is.True);
                Assert.That(customSettings.Common.Proxy.Username, Is.EqualTo("alice"));
                Assert.That(customSettings.Common.Proxy.Password, Is.EqualTo("secret"));

                Assert.That(systemRoot.ContainsKey("Proxy"), Is.False);
                Assert.That(systemProxy?.ContainsKey("IsEnabled"), Is.False);
                Assert.That(systemProxy?["Mode"]?.GetValue<string>(), Is.EqualTo("System"));
                Assert.That(systemSettings.Common.Proxy.Mode, Is.EqualTo(ProxyMode.System));
                Assert.That(systemSettings.Common.Proxy.IsCustomMode, Is.False);
                Assert.That(systemSettings.Common.Proxy.Endpoint, Is.EqualTo("http://127.0.0.1:8888"));
            }
        }
        finally
        {
            File.Delete(customTempFile);
            File.Delete(systemTempFile);
        }

        static void RunMigrationAndAssertCleanPatch(string filePath, IServiceProvider serviceProvider)
        {
            using var migrationProvider = new ServiceCollection()
                .AddSettingsMigration<_20261129180000_0_9_1_canary_20261201_31>()
                .BuildServiceProvider();
            var migrator = new SettingsMigrator(
                filePath,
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
        }
    }

    [Test]
    public void SettingsEngine_MigrateJsonInMemory_UpgradesLegacyAndPre07DocumentsWithoutSideEffects()
    {
        var pre07Root = JsonNode.Parse(
            """
            {
              "Version": "0.5.9",
              "Common": {
                "Proxy": {
                  "IsEnabled": true,
                  "Endpoint": "http://127.0.0.1:7890"
                }
              }
            }
            """)!.AsObject();

        SettingsInitializer.MigrateJsonInMemory(pre07Root);

        var proxy = pre07Root["Common"]?["Proxy"]?.AsObject();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pre07Root.ContainsKey("Proxy"), Is.False);
            Assert.That(proxy?.ContainsKey("IsEnabled"), Is.False);
            Assert.That(proxy?["Mode"]?.GetValue<string>(), Is.EqualTo("Custom"));
            Assert.That(proxy?["Endpoint"]?.GetValue<string>(), Is.EqualTo("http://127.0.0.1:7890"));
        }
    }

    [Test]
    public void DynamicWebProxy_ApplyProxySettings_SupportsNoneSystemAndCustomModes()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var proxySettings = new ProxySettings(services);
        var dynamicProxy = new DynamicWebProxy();
        var externalDestination = new Uri("https://example.com");

        proxySettings.Mode = ProxyMode.None;
        dynamicProxy.ApplyProxySettings(proxySettings);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dynamicProxy.IsBypassed(externalDestination), Is.True);
            Assert.That(dynamicProxy.GetProxy(externalDestination), Is.Null);
        }

        proxySettings.Mode = ProxyMode.Custom;
        proxySettings.Endpoint = "http://127.0.0.1:8888";
        dynamicProxy.ApplyProxySettings(proxySettings);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dynamicProxy.IsBypassed(externalDestination), Is.False);
            Assert.That(dynamicProxy.GetProxy(externalDestination), Is.EqualTo(new Uri("http://127.0.0.1:8888")));
        }

        proxySettings.Mode = ProxyMode.System;
        dynamicProxy.ApplyProxySettings(proxySettings);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                dynamicProxy.GetProxy(externalDestination),
                Is.EqualTo(HttpClient.DefaultProxy.GetProxy(externalDestination)));
        }
    }
}
