using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Everywhere.Extensions;
using Everywhere.Web;

namespace Everywhere.Mods.WebSearch.Parallel;

/// <summary>
/// Web search connector for the Parallel Search MCP endpoint (https://docs.parallel.ai/integrations/mcp/search-mcp).
/// Supports both anonymous keyless access and optional Bearer API key authentication.
/// </summary>
public sealed partial class ParallelConnector(string? apiKey, HttpClient httpClient, Uri uri) : IWebSearchEngineConnector
{
    private const string McpProtocolVersion = "2025-03-26";
    private const int MinCount = 1;
    private const int MaxCount = 20;

    /// <inheritdoc />
    public async Task<IEnumerable<WebSearchResult>> SearchAsync(
        string query,
        int count,
        CancellationToken cancellationToken = default)
    {
        count = Math.Clamp(count, MinCount, MaxCount);

        var (sessionId, initResponse) = await SendRpcAsync(
                new InitializeRequest(
                    "2.0",
                    1,
                    "initialize",
                    new InitializeParams(
                        McpProtocolVersion,
                        new EmptyObject(),
                        new ClientInfo("Everywhere", "1.0.0"))),
                sessionId: null,
                ParallelJsonSerializerContext.Default.InitializeRequest,
                cancellationToken)
            .ConfigureAwait(false);

        EnsureNoRpcError(initResponse);

        var (_, callResponse) = await SendRpcAsync(
                new ToolCallRequest(
                    "2.0",
                    2,
                    "tools/call",
                    new ToolCallParams(
                        "web_search",
                        new WebSearchArguments(query, [query]))),
                sessionId,
                ParallelJsonSerializerContext.Default.ToolCallRequest,
                cancellationToken)
            .ConfigureAwait(false);

        EnsureNoRpcError(callResponse);

        var result = callResponse.Result ??
            throw new InvalidDataException("Parallel Search MCP returned an empty tool result.");

        if (result.IsError == true)
        {
            var errorMessage = string.Join(
                "\n",
                result.Content?
                    .Select(static item => item.Text)
                    .Where(static text => !string.IsNullOrWhiteSpace(text)) ?? []);
            throw new HttpRequestException($"Parallel Search MCP tool failed: {errorMessage}");
        }

        var payload = ExtractPayload(result) ??
            throw new InvalidDataException("Parallel Search MCP returned no structured search results.");

        if (payload.Results is null)
        {
            return [];
        }

        return
        [
            .. payload.Results
                .Where(static item => !string.IsNullOrWhiteSpace(item.Url))
                .Take(count)
                .Select(static item => new WebSearchResult(FormatSnippet(item))
                {
                    Name = item.Title,
                    Link = item.Url
                })
        ];
    }

    private async Task<(string? SessionId, JsonRpcResponse Response)> SendRpcAsync<TRequest>(
        TRequest payload,
        string? sessionId,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRequest> requestTypeInfo,
        CancellationToken cancellationToken)
    {
        using var requestMessage = new HttpRequestMessage(HttpMethod.Post, uri);
        requestMessage.Headers.Add("Accept", "application/json, text/event-stream");
        requestMessage.Content = JsonContent.Create(payload, requestTypeInfo);

        if (!apiKey.IsNullOrWhiteSpace())
        {
            requestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            requestMessage.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        }

        using var responseMessage = await httpClient.SendAsync(requestMessage, cancellationToken).ConfigureAwait(false);
        if (!responseMessage.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Web Search API returned error ({responseMessage.ReasonPhrase}) {await TryReadErrorContentAsync(responseMessage, cancellationToken)}",
                null,
                responseMessage.StatusCode);
        }

        var nextSessionId = sessionId;
        if (responseMessage.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues))
        {
            nextSessionId = sessionValues.FirstOrDefault() ?? sessionId;
        }

        var rawBody = await responseMessage.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var mediaType = responseMessage.Content.Headers.ContentType?.MediaType;
        var parsedResponse = string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)
            ? ParseSseResponse(rawBody)
            : JsonSerializer.Deserialize(rawBody, ParallelJsonSerializerContext.Default.JsonRpcResponse);

        return parsedResponse is not null
            ? (nextSessionId, parsedResponse)
            : throw new HttpRequestException("Parallel Search MCP returned an empty JSON-RPC response.", null, responseMessage.StatusCode);
    }

    private static JsonRpcResponse? ParseSseResponse(string sseBody)
    {
        JsonRpcResponse? lastResponse = null;
        var dataBuffer = new StringBuilder();

        using var reader = new StringReader(sseBody);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0)
            {
                FlushEvent();
                continue;
            }

            if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var content = line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..];
                if (dataBuffer.Length > 0)
                {
                    dataBuffer.AppendLine();
                }

                dataBuffer.Append(content);
            }
        }

        FlushEvent();
        return lastResponse;

        void FlushEvent()
        {
            if (dataBuffer.Length == 0) return;

            var json = dataBuffer.ToString().Trim();
            dataBuffer.Clear();
            if (json.Length == 0 || string.Equals(json, "[DONE]", StringComparison.OrdinalIgnoreCase)) return;

            var candidate = JsonSerializer.Deserialize(json, ParallelJsonSerializerContext.Default.JsonRpcResponse);
            if (candidate is not null && (candidate.Result is not null || candidate.Error is not null))
            {
                lastResponse = candidate;
            }
        }
    }

    private static void EnsureNoRpcError(JsonRpcResponse response)
    {
        if (response.Error is { } error)
        {
            throw new HttpRequestException($"Parallel Search MCP returned error ({error.Code}): {error.Message}");
        }
    }

    private static SearchPayload? ExtractPayload(ToolCallResult result)
    {
        if (result.StructuredContent is { ValueKind: JsonValueKind.Object } structured)
        {
            var payload = structured.Deserialize(ParallelJsonSerializerContext.Default.SearchPayload);
            if (payload is not null)
            {
                return payload;
            }
        }

        if (result.Content is null) return null;

        foreach (var block in result.Content)
        {
            if (string.IsNullOrWhiteSpace(block.Text)) continue;

            try
            {
                var payload = JsonSerializer.Deserialize(block.Text, ParallelJsonSerializerContext.Default.SearchPayload);
                if (payload is not null)
                {
                    return payload;
                }
            }
            catch (JsonException)
            {
                // Ignore non-JSON text blocks and inspect any remaining content blocks.
            }
        }

        return null;
    }

    private static string FormatSnippet(SearchResultItem item)
    {
        if (item.Excerpts is { Count: > 0 })
        {
            var excerpts = item.Excerpts.Where(static excerpt => !string.IsNullOrWhiteSpace(excerpt)).ToArray();
            if (excerpts.Length > 0)
            {
                return string.Join("\n\n", excerpts);
            }
        }

        return item.Description ?? string.Empty;
    }

    private static async Task<string?> TryReadErrorContentAsync(HttpResponseMessage responseMessage, CancellationToken cancellationToken)
    {
        try
        {
            var content = await responseMessage.Content
                .ReadAsStringAsync(cancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(1), cancellationToken)
                .ConfigureAwait(false);
            return content.SafeSubstring(0, 1024);
        }
        catch
        {
            return null;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        httpClient.Dispose();
    }

    [JsonSerializable(typeof(InitializeRequest))]
    [JsonSerializable(typeof(ToolCallRequest))]
    [JsonSerializable(typeof(JsonRpcResponse))]
    [JsonSerializable(typeof(SearchPayload))]
    private partial class ParallelJsonSerializerContext : JsonSerializerContext;

    private sealed record EmptyObject;

    private sealed record ClientInfo(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("version")] string Version
    );

    private sealed record InitializeParams(
        [property: JsonPropertyName("protocolVersion")] string ProtocolVersion,
        [property: JsonPropertyName("capabilities")] EmptyObject Capabilities,
        [property: JsonPropertyName("clientInfo")] ClientInfo ClientInfo
    );

    private sealed record InitializeRequest(
        [property: JsonPropertyName("jsonrpc")] string JsonRpc,
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("method")] string Method,
        [property: JsonPropertyName("params")] InitializeParams Params
    );

    private sealed record WebSearchArguments(
        [property: JsonPropertyName("objective")] string Objective,
        [property: JsonPropertyName("search_queries")] IReadOnlyList<string> SearchQueries
    );

    private sealed record ToolCallParams(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("arguments")] WebSearchArguments Arguments
    );

    private sealed record ToolCallRequest(
        [property: JsonPropertyName("jsonrpc")] string JsonRpc,
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("method")] string Method,
        [property: JsonPropertyName("params")] ToolCallParams Params
    );

    public sealed class JsonRpcResponse
    {
        [JsonPropertyName("result")]
        public ToolCallResult? Result { get; init; }

        [JsonPropertyName("error")]
        public JsonRpcError? Error { get; init; }
    }

    public sealed class JsonRpcError
    {
        [JsonPropertyName("code")]
        public int Code { get; init; }

        [JsonPropertyName("message")]
        public string? Message { get; init; }
    }

    public sealed class ToolCallResult
    {
        [JsonPropertyName("isError")]
        public bool? IsError { get; init; }

        [JsonPropertyName("content")]
        public IReadOnlyList<ToolContentBlock>? Content { get; init; }

        [JsonPropertyName("structuredContent")]
        public JsonElement? StructuredContent { get; init; }
    }

    public sealed class ToolContentBlock
    {
        [JsonPropertyName("type")]
        public string? Type { get; init; }

        [JsonPropertyName("text")]
        public string? Text { get; init; }
    }

    public sealed class SearchPayload
    {
        [JsonPropertyName("search_id")]
        public string? SearchId { get; init; }

        [JsonPropertyName("results")]
        public IReadOnlyList<SearchResultItem>? Results { get; init; }
    }

    public sealed class SearchResultItem
    {
        [JsonPropertyName("title")]
        public string? Title { get; init; }

        [JsonPropertyName("url")]
        public string? Url { get; init; }

        [JsonPropertyName("description")]
        public string? Description { get; init; }

        [JsonPropertyName("excerpts")]
        public IReadOnlyList<string>? Excerpts { get; init; }
    }
}
