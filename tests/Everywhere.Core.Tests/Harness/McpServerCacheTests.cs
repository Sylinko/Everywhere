using System.Text.Json;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Everywhere.Chat.Plugins;
using Everywhere.Common;
using Everywhere.Harness.Mcp;
using Everywhere.ProcessIsolation.Watchdog;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NSubstitute;

namespace Everywhere.Core.Tests.Harness;

public sealed class McpServerCacheTests
{
    private string _cacheDirectory = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _cacheDirectory = Path.Combine(Path.GetTempPath(), "Everywhere.McpCache.Tests", Guid.NewGuid().ToString("N"));
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_cacheDirectory))
        {
            Directory.Delete(_cacheDirectory, recursive: true);
        }
    }

    [Test]
    public void FileMcpServerCache_SaveLoadAndRemove_RoundTripsWithoutTemporaryLeftovers()
    {
        var cache = new FileMcpServerCache(_cacheDirectory, NullLogger<FileMcpServerCache>.Instance);
        var pluginId = Guid.NewGuid();
        var schema = JsonElement.Parse("""{"type":"object","properties":{"query":{"type":"string"}}}""");
        var initialState = new McpCachedServerState(
            [
                new McpCachedTool(
                    "search_docs",
                    new Tool
                    {
                        Name = "search/docs",
                        Description = "Search docs",
                        InputSchema = schema
                    })
            ],
            "https://example.com/icon.svg");

        cache.Save(pluginId, initialState);
        var loaded = cache.Load(pluginId);

        Assert.That(loaded, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded?.IconSource, Is.EqualTo("https://example.com/icon.svg"));
            Assert.That(loaded?.Tools, Has.Count.EqualTo(1));
            Assert.That(loaded?.Tools[0].Name, Is.EqualTo("search_docs"));
            Assert.That(loaded?.Tools[0].Tool.Name, Is.EqualTo("search/docs"));
            Assert.That(loaded?.Tools[0].Tool.Description, Is.EqualTo("Search docs"));
            Assert.That(Directory.GetFiles(_cacheDirectory, "*.tmp"), Is.Empty);
        }

        // Overwriting atomically updates both tools and clears IconSource when null.
        cache.Save(
            pluginId,
            new McpCachedServerState(
                [new McpCachedTool("ping", new Tool { Name = "ping", InputSchema = schema })],
                IconSource: null));
        var overwritten = cache.Load(pluginId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(overwritten?.IconSource, Is.Null);
            Assert.That(overwritten?.Tools.Select(static t => t.Name), Is.EqualTo((string[])["ping"]));
            Assert.That(Directory.GetFiles(_cacheDirectory, "*.tmp"), Is.Empty);
        }

        cache.Remove(pluginId);
        Assert.That(cache.Load(pluginId), Is.Null);
        Assert.DoesNotThrow(() => cache.Remove(Guid.NewGuid()));
    }

    [Test]
    public void FileMcpServerCache_Load_ReturnsNullOnMissingCorruptEmptyOrOversizedFiles()
    {
        Directory.CreateDirectory(_cacheDirectory);
        var cache = new FileMcpServerCache(_cacheDirectory, NullLogger<FileMcpServerCache>.Instance);

        var missingId = Guid.NewGuid();
        var corruptId = Guid.NewGuid();
        var emptyId = Guid.NewGuid();
        var oversizedId = Guid.NewGuid();

        File.WriteAllText(Path.Combine(_cacheDirectory, $"{corruptId:N}.json"), "{not valid json");
        File.WriteAllBytes(Path.Combine(_cacheDirectory, $"{emptyId:N}.json"), []);
        using (var stream = File.Create(Path.Combine(_cacheDirectory, $"{oversizedId:N}.json")))
        {
            stream.SetLength(FileMcpServerCache.MaximumCacheFileBytes + 1);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.Load(missingId), Is.Null);
            Assert.That(cache.Load(corruptId), Is.Null);
            Assert.That(cache.Load(emptyId), Is.Null);
            Assert.That(cache.Load(oversizedId), Is.Null);
        }
    }

    [AvaloniaTest]
    public async Task ManagedMcpClient_Constructor_RestoresOrderedToolsAndValidatedIconFromCache()
    {
        var cache = new FileMcpServerCache(_cacheDirectory, NullLogger<FileMcpServerCache>.Instance);
        var schema = JsonElement.Parse("""{"type":"object","properties":{}}""");

        using var safePlugin = new McpChatPlugin(
            Guid.NewGuid(),
            new StdioMcpTransportConfiguration { Name = "SafeServer", Command = "npx" });
        cache.Save(
            safePlugin.Id,
            new McpCachedServerState(
                [
                    new McpCachedTool("zeta", new Tool { Name = "zeta", InputSchema = schema }),
                    new McpCachedTool("alpha", new Tool { Name = "alpha", InputSchema = schema })
                ],
                "https://example.com/server.png"));

        using var unsafePlugin = new McpChatPlugin(
            Guid.NewGuid(),
            new StdioMcpTransportConfiguration { Name = "UnsafeIconServer", Command = "npx" });
        cache.Save(
            unsafePlugin.Id,
            new McpCachedServerState(
                [new McpCachedTool("only", new Tool { Name = "only", InputSchema = schema })],
                "file:///C:/secret.png"));

        await using var services = new ServiceCollection()
            .AddSingleton(Substitute.For<IHttpClientFactory>())
            .AddSingleton(Substitute.For<IWatchdogManager>())
            .AddSingleton(Substitute.For<IRuntimeManager>())
            .AddSingleton<IMcpServerCache>(cache)
            .BuildServiceProvider();

        await using var safeClient = new ManagedMcpClient(safePlugin, services, NullLoggerFactory.Instance);
        await using var unsafeClient = new ManagedMcpClient(unsafePlugin, services, NullLoggerFactory.Instance);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(safePlugin.Functions.Select(static f => f.Name), Is.EqualTo((string[])["alpha", "zeta"]));
            Assert.That(
                safePlugin.BeautifulIcon,
                Is.EqualTo(new ChatPluginBeautifulIcon.AsyncImageSource("https://example.com/server.png")));

            Assert.That(unsafePlugin.Functions.Select(static f => f.Name), Is.EqualTo((string[])["only"]));
            Assert.That(unsafePlugin.BeautifulIcon, Is.Null);
        }
    }
}
