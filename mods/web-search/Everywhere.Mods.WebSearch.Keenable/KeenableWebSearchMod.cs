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

namespace Everywhere.Mods.WebSearch.Keenable;

/// <summary>
/// Web search provider for Keenable.
/// </summary>
public sealed class KeenableWebSearchEngineProvider(
    ObservableCollection<ApiKey> apiKeys,
    string? iconUrl
) : OptionalApiKeyWebSearchEngineProvider(
    "Keenable",
    new DirectLocaleKey("Keenable"),
    iconUrl,
    "https://docs.keenable.ai",
    "https://api.keenable.ai/v1/search",
    apiKeys)
{
    public override IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory) =>
        new KeenableConnector(
            Configuration.ApiKey.GetKey(ApiKey), // can be null, then the keyless endpoint is used
            httpClientFactory.CreateClient(),
            EnsureUri(ActualEndPoint));
}

/// <summary>
/// Registers the Keenable web search engine provider with the host registry and persists its settings.
/// </summary>
public sealed class KeenableWebSearchMod : IMod, IAsyncDisposable
{
    private IModContext? _context;
    private IAsyncDisposable? _registration;
    private SettingsEngine<KeenableWebSearchEngineProvider>? _settings;

    /// <inheritdoc />
    public async ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
    {
        _context = context;

        var hostSettings = context.Services.GetRequiredService<Settings>();
        var iconPath = Path.Combine(context.InstallationDirectory, "Assets", "Keenable.svg");
        var iconUrl = File.Exists(iconPath) ? new Uri(Path.GetFullPath(iconPath)).AbsoluteUri : null;
        var provider = new KeenableWebSearchEngineProvider(hostSettings.Plugin.WebSearchEngine.ApiKeys, iconUrl);

        _settings = await context.OpenSettingsAsync(
                provider,
                new SemanticVersion(1),
                KeenableSettingsJsonSerializerContext.Default.Options,
                new KeenableSettingsDescriptors(),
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

[GeneratedSettingsDescriptor(typeof(KeenableWebSearchEngineProvider))]
public partial class KeenableSettingsDescriptors;

[JsonSourceGenerationOptions(IgnoreReadOnlyProperties = true, WriteIndented = true)]
[JsonSerializable(typeof(KeenableWebSearchEngineProvider))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(Guid))]
internal partial class KeenableSettingsJsonSerializerContext : JsonSerializerContext;
