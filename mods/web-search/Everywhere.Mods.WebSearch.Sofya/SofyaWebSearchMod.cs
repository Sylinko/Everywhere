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

namespace Everywhere.Mods.WebSearch.Sofya;

/// <summary>
/// Web search provider for Sofya.
/// </summary>
public sealed class SofyaWebSearchEngineProvider(
    ObservableCollection<ApiKey> apiKeys,
    string? iconUrl
) : ApiKeyWebSearchEngineProvider(
    "Sofya",
    new DirectLocaleKey("Sofya"),
    iconUrl,
    "https://sofya.co/docs",
    "https://sofya.co/v1/search",
    apiKeys)
{
    public override IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory) =>
        new SofyaConnector(
            EnsureApiKey(ApiKey),
            httpClientFactory.CreateClient(),
            EnsureUri(ActualEndPoint));
}

/// <summary>
/// Registers the Sofya web search engine provider with the host registry and persists its settings.
/// </summary>
public sealed class SofyaWebSearchMod : IMod, IAsyncDisposable
{
    private IModContext? _context;
    private IAsyncDisposable? _registration;
    private SettingsEngine<SofyaWebSearchEngineProvider>? _settings;

    /// <inheritdoc />
    public async ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
    {
        _context = context;

        var hostSettings = context.Services.GetRequiredService<Settings>();
        var iconPath = Path.Combine(context.InstallationDirectory, "Assets", "Sofya.svg");
        var iconUrl = File.Exists(iconPath) ? new Uri(Path.GetFullPath(iconPath)).AbsoluteUri : null;
        var provider = new SofyaWebSearchEngineProvider(hostSettings.Plugin.WebSearchEngine.ApiKeys, iconUrl);

        _settings = await context.OpenSettingsAsync(
                provider,
                new SemanticVersion(1),
                SofyaSettingsJsonSerializerContext.Default.Options,
                new SofyaSettingsDescriptors(),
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

[GeneratedSettingsDescriptor(typeof(SofyaWebSearchEngineProvider))]
public partial class SofyaSettingsDescriptors;

[JsonSourceGenerationOptions(IgnoreReadOnlyProperties = true, WriteIndented = true)]
[JsonSerializable(typeof(SofyaWebSearchEngineProvider))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(Guid))]
internal partial class SofyaSettingsJsonSerializerContext : JsonSerializerContext;
