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

namespace Everywhere.Mods.WebSearch.UniFuncs;

/// <summary>
/// Web search provider for UniFuncs.
/// </summary>
public sealed class UniFuncsWebSearchEngineProvider(
    ObservableCollection<ApiKey> apiKeys,
    string? iconUrl
) : ApiKeyWebSearchEngineProvider(
    "UniFuncs",
    new DirectLocaleKey("UniFuncs"),
    iconUrl,
    "https://www.unifuncs.com",
    "https://api.unifuncs.com/api/web-search/search",
    apiKeys)
{
    public override IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory) =>
        new UniFuncsConnector(
            EnsureApiKey(ApiKey),
            httpClientFactory.CreateClient(),
            EnsureUri(ActualEndPoint));
}

/// <summary>
/// Registers the UniFuncs web search engine provider with the host registry and persists its settings.
/// </summary>
public sealed class UniFuncsWebSearchMod : IMod, IAsyncDisposable
{
    private IModContext? _context;
    private IAsyncDisposable? _registration;
    private SettingsEngine<UniFuncsWebSearchEngineProvider>? _settings;

    /// <inheritdoc />
    public async ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
    {
        _context = context;

        var hostSettings = context.Services.GetRequiredService<Settings>();
        var iconPath = Path.Combine(context.InstallationDirectory, "Assets", "UniFuncs.png");
        var iconUrl = File.Exists(iconPath) ? new Uri(Path.GetFullPath(iconPath)).AbsoluteUri : null;
        var provider = new UniFuncsWebSearchEngineProvider(hostSettings.Plugin.WebSearchEngine.ApiKeys, iconUrl);

        _settings = await context.OpenSettingsAsync(
                provider,
                new SemanticVersion(1),
                UniFuncsSettingsJsonSerializerContext.Default.Options,
                new UniFuncsSettingsDescriptors(),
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

[GeneratedSettingsDescriptor(typeof(UniFuncsWebSearchEngineProvider))]
public partial class UniFuncsSettingsDescriptors;

[JsonSourceGenerationOptions(IgnoreReadOnlyProperties = true, WriteIndented = true)]
[JsonSerializable(typeof(UniFuncsWebSearchEngineProvider))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(Guid))]
internal partial class UniFuncsSettingsJsonSerializerContext : JsonSerializerContext;
