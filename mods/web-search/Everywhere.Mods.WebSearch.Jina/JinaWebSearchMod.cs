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

namespace Everywhere.Mods.WebSearch.Jina;

/// <summary>
/// Web search provider for Jina Search.
/// </summary>
public sealed class JinaWebSearchEngineProvider(
    ObservableCollection<ApiKey> apiKeys,
    string? iconUrl
) : ApiKeyWebSearchEngineProvider(
    "Jina",
    new DirectLocaleKey("Jina"),
    iconUrl,
    "https://jina.ai",
    "https://s.jina.ai",
    apiKeys)
{
    public override IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory) =>
        new JinaConnector(
            EnsureApiKey(ApiKey),
            httpClientFactory.CreateClient(),
            EnsureUri(ActualEndPoint));
}

/// <summary>
/// Registers the Jina web search engine provider with the host registry and persists its settings.
/// </summary>
public sealed class JinaWebSearchMod : IMod, IAsyncDisposable
{
    private IModContext? _context;
    private IAsyncDisposable? _registration;
    private SettingsEngine<JinaWebSearchEngineProvider>? _settings;

    /// <inheritdoc />
    public async ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
    {
        _context = context;

        var hostSettings = context.Services.GetRequiredService<Settings>();
        var iconPath = Path.Combine(context.InstallationDirectory, "Assets", "Jina.svg");
        var iconUrl = File.Exists(iconPath) ? new Uri(Path.GetFullPath(iconPath)).AbsoluteUri : null;
        var provider = new JinaWebSearchEngineProvider(hostSettings.Plugin.WebSearchEngine.ApiKeys, iconUrl);

        _settings = await context.OpenSettingsAsync(
                provider,
                new SemanticVersion(1),
                JinaSettingsJsonSerializerContext.Default.Options,
                new JinaSettingsDescriptors(),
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

[GeneratedSettingsDescriptor(typeof(JinaWebSearchEngineProvider))]
public partial class JinaSettingsDescriptors;

[JsonSourceGenerationOptions(IgnoreReadOnlyProperties = true, WriteIndented = true)]
[JsonSerializable(typeof(JinaWebSearchEngineProvider))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(Guid))]
internal partial class JinaSettingsJsonSerializerContext : JsonSerializerContext;
