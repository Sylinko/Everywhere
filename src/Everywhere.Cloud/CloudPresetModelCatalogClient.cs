using System.Text.Json;
using Everywhere.AI;

namespace Everywhere.Cloud;

internal sealed class CloudPresetModelCatalogClient(
    IHttpClientFactory httpClientFactory,
    string httpClientName,
    Uri? baseUri,
    long maximumResponseBytes
) : ModelCatalogHttpClient<CloudPresetCatalogSnapshot>(httpClientFactory, httpClientName)
{
    protected override long? MaximumResponseBytes => maximumResponseBytes;

    protected override HttpRequestMessage CreateRequest() =>
        new(HttpMethod.Get, baseUri is not null ? new Uri(baseUri, "catalog/v1/presets") : new Uri("catalog/v1/presets", UriKind.Relative));

    protected override CloudPresetCatalogSnapshot ReadResponse(HttpResponseMessage response, ReadOnlySpan<byte> content)
    {
        EnsureSuccessStatusCode(response, "everywhere-cloud preset catalog");

        return JsonSerializer.Deserialize(content, CloudPresetCatalogJsonContext.Default.CloudPresetCatalogSnapshot)
            ?? throw new InvalidDataException("Cloud preset catalog response was null.");
    }
}
