using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Everywhere.Extensions;
using Everywhere.Web;

namespace Everywhere.Mods.WebSearch.Sofya;

/// <summary>
/// Web search connector for the Sofya Search API (https://sofya.co/docs).
/// Sends <c>POST /v1/search</c> with a Bearer token and maps up to 20 results.
/// </summary>
public sealed partial class SofyaConnector(string apiKey, HttpClient httpClient, Uri uri)
    : WebSearchClient<SofyaConnector.Response>(httpClient, new Range(1, 20))
{
    protected override JsonTypeInfo<Response> JsonTypeInfo => SofyaJsonSerializerContext.Default.Response;

    protected override HttpRequestMessage CreateSearchRequest(string query, int count)
    {
        return new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Headers =
            {
                { "Accept", "application/json" },
                { "Authorization", $"Bearer {apiKey}" }
            },
            Content = JsonContent.Create(new Request(query, count), SofyaJsonSerializerContext.Default.Request)
        };
    }

    [JsonSerializable(typeof(Request))]
    [JsonSerializable(typeof(Response))]
    private partial class SofyaJsonSerializerContext : JsonSerializerContext;

    private sealed record Request(
        [property: JsonPropertyName("query")] string Query,
        [property: JsonPropertyName("max_results")] int MaxResults
    );

    public sealed class Response : IWebSearchResponse
    {
        [JsonPropertyName("results")]
        public IReadOnlyList<Result>? Results { get; init; }

        public IEnumerable<WebSearchResult> ToResults()
        {
            if (Results is null)
            {
                throw new InvalidDataException("Sofya Web Search API returned no results field.");
            }

            return Results
                .Where(static item => !item.Url.IsNullOrWhiteSpace())
                .Select(static item => new WebSearchResult(item.Content ?? item.Snippet ?? item.Description ?? string.Empty)
                {
                    Name = item.Title,
                    Link = item.Url,
                });
        }
    }

    public sealed class Result
    {
        /// <summary>
        /// Gets the title of the page.
        /// </summary>
        [JsonPropertyName("title")]
        public string? Title { get; init; }

        /// <summary>
        /// Gets the canonical URL of the page.
        /// </summary>
        [JsonPropertyName("url")]
        public string? Url { get; init; }

        /// <summary>
        /// Gets the extracted page content returned in basic mode.
        /// </summary>
        [JsonPropertyName("content")]
        public string? Content { get; init; }

        /// <summary>
        /// Gets the fallback snippet returned when full content is absent.
        /// </summary>
        [JsonPropertyName("snippet")]
        public string? Snippet { get; init; }

        /// <summary>
        /// Gets the fallback meta description returned when content and snippet are absent.
        /// </summary>
        [JsonPropertyName("description")]
        public string? Description { get; init; }
    }
}
