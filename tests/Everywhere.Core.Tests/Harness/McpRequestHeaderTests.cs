using Avalonia.Headless.NUnit;
using Everywhere.Chat.Plugins;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Harness.Mcp;
using Everywhere.ProcessIsolation.Watchdog;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using NSubstitute;

namespace Everywhere.Core.Tests.Harness;

public sealed class McpRequestHeaderTests
{
    [AvaloniaTest]
    public async Task StartMcpClient_WithInvalidOptionalHeaders_ConnectsUsingOnlyTheValidHeaders()
    {
        var server = new McpTestServer
        {
            InspectRequest = request =>
            {
                Assert.That(request.Headers.GetValues("X-Tenant"), Is.EqualTo(new[] { "acme" }));
                Assert.That(request.Headers.Contains("X-Broken"), Is.False);
            }
        };
        var services = new ServiceCollection();
        services.AddHttpClient(McpServiceExtensions.McpClientName).ConfigurePrimaryHttpMessageHandler(() => server);
        services.AddSingleton<Settings>();
        services.AddSingleton(Substitute.For<IRuntimeManager>());
        services.AddSingleton(Substitute.For<IWatchdogManager>());
        services.AddSingleton(Substitute.For<IKeyValueStorage>());
        await using var provider = services.BuildServiceProvider();
        await using var manager = new ChatPluginManager(
            provider,
            [],
            provider.GetRequiredService<Settings>(),
            provider.GetRequiredService<IRuntimeManager>(),
            NullLogger<ChatPluginManager>.Instance);

        var configuration = new HttpMcpTransportConfiguration
        {
            Name = "Example",
            Endpoint = "https://example.invalid/mcp",
            TransportMode = HttpTransportMode.StreamableHttp,
            Headers =
            [
                new ObservableKeyValuePair<string, string>("Bad Name", "preserved"),
                new ObservableKeyValuePair<string, string>("X-Broken", "two\nlines"),
                new ObservableKeyValuePair<string, string>("X-Tenant", "acme")
            ]
        };
        Assert.That(configuration.Validate(), Is.True);
        var plugin = manager.CreateMcpPlugin(configuration);
        await manager.StartMcpClientAsync(plugin);

        Assert.That(server.Requests, Does.Contain(("example", "tools/list")));
        Assert.That(plugin.IsRunning, Is.True);
        Assert.That(configuration.Headers, Has.Count.EqualTo(3));

        configuration.Endpoint = string.Empty;
        Assert.That(configuration.Validate(), Is.False);
    }
}
