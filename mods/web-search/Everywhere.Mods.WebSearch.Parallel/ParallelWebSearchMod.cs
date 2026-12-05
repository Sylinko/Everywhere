using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using Avalonia.Threading;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Configuration.Engine;
using Everywhere.I18N;
using Everywhere.Modding.Abstractions;
using Everywhere.Web;
using Microsoft.Extensions.DependencyInjection;

namespace Everywhere.Mods.WebSearch.Parallel;

/// <summary>
/// Web search provider for Parallel Search MCP.
/// </summary>
public sealed class ParallelWebSearchEngineProvider(
    ObservableCollection<ApiKey> apiKeys,
    string? iconUrl
) : OptionalApiKeyWebSearchEngineProvider(
    "Parallel",
    new DirectLocaleKey("Parallel"),
    iconUrl,
    "https://docs.parallel.ai/integrations/mcp/search-mcp",
    "https://search.parallel.ai/mcp",
    apiKeys)
{
    public override IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory) =>
        new ParallelConnector(
            Configuration.ApiKey.GetKey(ApiKey),
            httpClientFactory.CreateClient(),
            EnsureUri(ActualEndPoint));
}

/// <summary>
/// Registers the Parallel web search engine provider with the host registry and persists its settings.
/// </summary>
public sealed class ParallelWebSearchMod : IMod, IAsyncDisposable
{
    private IModContext? _context;
    private IAsyncDisposable? _registration;
    private SettingsEngine<ParallelWebSearchEngineProvider>? _settings;

    /// <inheritdoc />
    public async ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
    {
        _context = context;

        var hostSettings = context.Services.GetRequiredService<Settings>();
        var iconPath = Path.Combine(context.InstallationDirectory, "Assets", "Parallel.svg");
        var iconUrl = File.Exists(iconPath) ? new Uri(Path.GetFullPath(iconPath)).AbsoluteUri : null;
        var provider = new ParallelWebSearchEngineProvider(hostSettings.Plugin.WebSearchEngine.ApiKeys, iconUrl);

        _settings = await context.OpenSettingsAsync(
                provider,
                new SemanticVersion(1),
                ParallelSettingsJsonSerializerContext.Default.Options,
                new ParallelSettingsDescriptors(),
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var registry = context.Services.GetRequiredService<IWebSearchEngineRegistry>();
        _registration = registry.RegisterProvider(provider);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_registration is { } registration)
            {
                if (_context?.StopReason == ModStopReason.Exit)
                {
                    await registration.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    await Dispatcher.UIThread.InvokeAsync(async () => await registration.DisposeAsync());
                }
            }
        }
        finally
        {
            if (_settings is not null)
            {
                await _settings.DisposeAsync().ConfigureAwait(false);
            }

            _registration = null;
            _settings = null;
            _context = null;
        }
    }
}

[GeneratedSettingsDescriptor(typeof(ParallelWebSearchEngineProvider))]
public partial class ParallelSettingsDescriptors;

[JsonSourceGenerationOptions(IgnoreReadOnlyProperties = true, WriteIndented = true)]
[JsonSerializable(typeof(ParallelWebSearchEngineProvider))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(Guid))]
internal partial class ParallelSettingsJsonSerializerContext : JsonSerializerContext;
