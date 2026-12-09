using System.Text.Json;
using Everywhere.AI;
using Everywhere.Authentication;
using Everywhere.Cloud;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Initialization;
using Microsoft.Extensions.Logging;

namespace Everywhere.Harness;

/// <summary>
/// Factory for creating <see cref="ModelSession"/> instances from <see cref="Assistant"/> configurations.
/// </summary>
public sealed class ModelSessionFactory(
    IHttpClientFactory httpClientFactory,
    ILoggerFactory loggerFactory,
    IAuthenticationProviderRegistry authProviders,
    IAuthenticationHttpHandlerFactory authHttpHandlerFactory
) : IModelSessionFactory
{
    /// <inheritdoc />
    public ModelSession Create(Assistant assistant)
    {
        var sourceConfiguration = assistant.Configuration;
        AssistantConfiguration configuration;
        ModelSchemaOptions? schemaOptions;
        TimeSpan timeout;
        int maxRetries;
        KeyValuePair<string, string>[] requestHeaders;

        lock (sourceConfiguration)
        {
            configuration = AssistantSnapshotMapper.Copy(sourceConfiguration);
            maxRetries = assistant.RequestMaxRetries;
            timeout = TimeSpan.FromSeconds(Math.Clamp(assistant.RequestTimeoutSeconds, 1, 24 * 60 * 60));
            requestHeaders = configuration is OfficialAssistantConfiguration || !configuration.SupportsCustomRequestHeaders
                ? []
                : [.. assistant.RequestHeaders.GetEffectiveHeaders()];
            schemaOptions = configuration.Schema switch
            {
                ModelProviderSchema.OpenAI => AssistantSnapshotMapper.Copy(assistant.OpenAIOptions),
                ModelProviderSchema.OpenAIResponses => AssistantSnapshotMapper.Copy(assistant.OpenAIResponsesOptions),
                ModelProviderSchema.Anthropic => AssistantSnapshotMapper.Copy(assistant.AnthropicOptions),
                ModelProviderSchema.Google => AssistantSnapshotMapper.Copy(assistant.GoogleOptions),
                ModelProviderSchema.GoogleInteractions => AssistantSnapshotMapper.Copy(assistant.GoogleInteractionsOptions),
                ModelProviderSchema.Mistral => AssistantSnapshotMapper.Copy(assistant.MistralOptions),
                _ => null
            };
        }

        if (configuration.ModelId.IsNullOrWhiteSpace())
        {
            throw new HandledChatException.InvalidConfiguration(new InvalidOperationException("Model ID cannot be empty."));
        }

        IAuthenticationProvider? activeAuthProvider = null;
        if (configuration is UserAssistantConfiguration { Authentication: ExternalAuthentication activeExt })
        {
            if (!authProviders.TryGetProvider(activeExt.ProviderId, out activeAuthProvider))
            {
                throw new HandledChatException.InvalidConfiguration(
                    new InvalidOperationException($"Authentication provider '{activeExt.ProviderId}' is not available."),
                    new DynamicLocaleKey(LocaleKey.KernelMixinFactory_ExtensionProviderUnavailable));
            }

            if (!activeAuthProvider.SupportsCustomRequestHeaders)
            {
                requestHeaders = [];
            }

            if (!activeAuthProvider.SupportsSamplingParameters)
            {
                ClearSamplingParameters(schemaOptions);
            }
        }

        var connection = configuration switch
        {
            OfficialAssistantConfiguration => ResolveOfficialConnection(configuration, timeout, maxRetries),
            _ => ResolveUserConnection(configuration, timeout, maxRetries, requestHeaders, activeAuthProvider)
        };

        try
        {
            return (connection.Schema, schemaOptions) switch
            {
                (ModelProviderSchema.OpenAI, OpenAIOptions options) => new OpenAIModelSession(
                    configuration,
                    options,
                    connection,
                    loggerFactory),
                (ModelProviderSchema.OpenAIResponses, OpenAIResponsesOptions options) => new OpenAIResponsesModelSession(
                    configuration,
                    options,
                    connection,
                    loggerFactory),
                (ModelProviderSchema.Anthropic, AnthropicOptions options) => new AnthropicModelSession(
                    configuration,
                    options,
                    connection),
                (ModelProviderSchema.Google, GoogleOptions options) => new GoogleModelSession(
                    configuration,
                    options,
                    connection),
                (ModelProviderSchema.GoogleInteractions, GoogleInteractionsOptions options) => new GoogleInteractionsModelSession(
                    configuration,
                    options,
                    connection),
                (ModelProviderSchema.Mistral, MistralOptions options) => new MistralModelSession(
                    configuration,
                    options,
                    connection),
                (ModelProviderSchema.Ollama, _) => new OllamaModelSession(
                    configuration,
                    connection),
                _ => throw new HandledChatException.InvalidConfiguration(
                    new NotSupportedException($"Model provider schema '{connection.Schema}' is not supported."),
                    new DynamicLocaleKey(LocaleKey.KernelMixinFactory_UnsupportedModelProviderSchema))
            };
        }
        catch
        {
            connection.HttpClient.Dispose();
            throw;
        }
    }

    private ModelConnection ResolveOfficialConnection(AssistantConfiguration configuration, TimeSpan timeout, int maxRetries)
    {
        var schema = configuration.Schema;
        var endpoint = schema.NormalizeEndpoint(CloudConstants.AIGatewayBaseUrl) ??
            throw new HandledChatException.InvalidConfiguration.InvalidEndpoint(
                new InvalidOperationException("AI Gateway base URL is not configured."));

        var httpClient = httpClientFactory.CreateClient(nameof(ICloudClient));
        httpClient.Timeout = timeout;

        return new ModelConnection(schema, endpoint, ApiKey: null, httpClient, EnrichOfficialExceptionEvidence, maxRetries);
    }

    private ModelConnection ResolveUserConnection(
        AssistantConfiguration configuration,
        TimeSpan timeout,
        int maxRetries,
        KeyValuePair<string, string>[] requestHeaders,
        IAuthenticationProvider? resolvedAuthProvider
    )
    {
        if (!Uri.TryCreate(configuration.Endpoint, UriKind.Absolute, out _))
        {
            throw new HandledChatException.InvalidConfiguration.InvalidEndpoint(new InvalidOperationException("Invalid endpoint URL."));
        }

        var endpoint = configuration.Schema.NormalizeEndpoint(configuration.Endpoint) ??
            throw new HandledChatException.InvalidConfiguration.InvalidEndpoint(new InvalidOperationException("Endpoint cannot be empty."));

        if (configuration is UserAssistantConfiguration { Authentication: ExternalAuthentication extAuth })
        {
            var authProvider = resolvedAuthProvider ??
                throw new HandledChatException.InvalidConfiguration(
                    new InvalidOperationException($"Authentication provider '{extAuth.ProviderId}' is not available."),
                    new DynamicLocaleKey(LocaleKey.KernelMixinFactory_ExtensionProviderUnavailable));

            if (!authProvider.SupportsEndpoint(configuration.Schema, endpoint))
            {
                throw new HandledChatException.InvalidConfiguration(
                    new InvalidOperationException($"Authentication provider '{extAuth.ProviderId}' does not support the configured endpoint."));
            }

            var innerHandler = authHttpHandlerFactory.CreateHandler();
            HttpMessageHandler authHandler;
            try
            {
                authHandler = authProvider.CreateHttpHandler(extAuth, innerHandler);
            }
            catch
            {
                innerHandler.Dispose();
                throw;
            }

            var safeHeaders = authProvider.SupportsCustomRequestHeaders
                ? requestHeaders
                    .Where(static header => !string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
                    .ToArray()
                : [];
            var rootHandler = safeHeaders.Length > 0
                ? new CustomRequestHeadersHandler(safeHeaders, authHandler)
                : authHandler;

            var extHttpClient = new HttpClient(rootHandler, disposeHandler: true) { Timeout = timeout };
            return new ModelConnection(
                configuration.Schema,
                endpoint,
                ApiKey: null,
                extHttpClient,
                authProvider.EnrichExceptionEvidence,
                maxRetries,
                authProvider.NormalizeException);
        }

        string? apiKey = null;
        if (configuration is PresetAssistantConfiguration presetConfig)
        {
            var effectiveSchema = presetConfig.ModelProviderTemplate?.Schema ?? presetConfig.Schema;
            if (effectiveSchema != ModelProviderSchema.Ollama)
            {
                apiKey = ApiKey.GetKey(presetConfig.GetApiKeyId());
            }
        }
        else if (configuration is UserAssistantConfiguration { Authentication: not NoAuthentication } userConfig)
        {
            apiKey = ApiKey.GetKey(userConfig.GetApiKeyId());
        }

        HttpClient httpClient;
        if (requestHeaders.Length > 0 && httpClientFactory is IHttpMessageHandlerFactory httpHandlerFactory)
        {
            var handler = httpHandlerFactory.CreateHandler(NetworkExtension.CustomModelHttpClientName);
            httpClient = new HttpClient(new CustomRequestHeadersHandler(requestHeaders, handler), disposeHandler: true);
        }
        else
        {
            httpClient = httpClientFactory.CreateClient(NetworkExtension.CustomModelHttpClientName);
            foreach (var header in requestHeaders)
            {
                httpClient.DefaultRequestHeaders.Remove(header.Key);
                httpClient.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        httpClient.Timeout = timeout;

        return new ModelConnection(configuration.Schema, endpoint, apiKey, httpClient, null, maxRetries);
    }

    private static void ClearSamplingParameters(ModelSchemaOptions? options)
    {
        switch (options)
        {
            case OpenAIResponsesOptions r:
                r.Temperature = null;
                r.TopP = null;
                break;
            case OpenAIOptions o:
                o.Temperature = null;
                o.TopP = null;
                break;
            case AnthropicOptions a:
                a.Temperature = null;
                a.TopP = null;
                break;
            case GoogleOptions g:
                g.Temperature = null;
                g.TopP = null;
                break;
            case GoogleInteractionsOptions gi:
                gi.Temperature = null;
                gi.TopP = null;
                break;
            case MistralOptions m:
                m.Temperature = null;
                m.TopP = null;
                break;
        }
    }

    private static void EnrichOfficialExceptionEvidence(ChatExceptionEvidence evidence)
    {
        if (evidence.ResponseBody is not { } body) return;
        try
        {
            var payload = JsonSerializer.Deserialize(body, ApiPayloadJsonSerializerContext.Default.ApiPayload);
            if (payload is not { Success: false, Error: { } error }) return;
            if (error.Upstream is { } upstream)
            {
                evidence.GatewayStatusCode = evidence.StatusCode;
                evidence.StatusCode = upstream.StatusCode;
                using var upstreamBody = upstream.Body;
                evidence.ErrorCode = null;
                evidence.ErrorType = null;
                evidence.Parameter = null;
                evidence.ErrorMessage = null;
                ChatExceptionEvidenceExtractor.ExtractResponseBody(evidence, upstreamBody?.RootElement.GetRawText());
                return;
            }

            evidence.ConnectionErrorCode = error.Code;
            evidence.FriendlyMessageKey = ParseOfficialErrorCode(error.Code);
            evidence.ErrorMessage = error.Message;
        }
        catch (JsonException)
        {
            // Non-gateway and malformed response bodies retain their SDK/HTTP evidence.
        }
    }

    private static DynamicLocaleKey? ParseOfficialErrorCode(string? errorCode) => errorCode?.ToLowerInvariant() switch
    {
        "validation_error" or "invalid_request" =>
            new DynamicLocaleKey(LocaleKey.KernelMixinFactory_OfficialError_InvalidRequest),
        "invalid_model" or "model_not_found" =>
            new DynamicLocaleKey(LocaleKey.KernelMixinFactory_OfficialError_ModelUnavailable),
        "not_found" =>
            new DynamicLocaleKey(LocaleKey.FriendlyExceptionMessage_HttpRequest_NotFound),

        "auth_missing" or "auth_invalid" or "auth_expired" or "auth_insufficient_scope" =>
            new DynamicLocaleKey(LocaleKey.KernelMixinFactory_OfficialError_Authentication),

        "billing_insufficient_credits" or "billing_insufficient_tier" =>
            new DynamicLocaleKey(LocaleKey.HandledChatException_QuotaExceeded),
        "billing_user_not_found" or "user_not_found" =>
            new DynamicLocaleKey(LocaleKey.KernelMixinFactory_OfficialError_BillingAccountNotFound),
        "billing_user_banned" =>
            new DynamicLocaleKey(LocaleKey.KernelMixinFactory_OfficialError_AccountSuspended),

        "request_entity_too_large" =>
            new DynamicLocaleKey(LocaleKey.KernelMixinFactory_OfficialError_RequestTooLarge),

        "upstream_timeout" =>
            new DynamicLocaleKey(LocaleKey.HandledChatException_Timeout),
        "upstream_unavailable" or "internal_error" or "config_error" or "deduct_credits" =>
            new DynamicLocaleKey(LocaleKey.HandledChatException_ServiceUnavailable),

        "rate_limit_api" =>
            new DynamicLocaleKey(LocaleKey.KernelMixinFactory_OfficialError_RateLimitApi),
        "rate_limit_llm_burst" =>
            new DynamicLocaleKey(LocaleKey.KernelMixinFactory_OfficialError_RateLimitLlmBurst),
        "rate_limit_llm_2h" =>
            new DynamicLocaleKey(LocaleKey.KernelMixinFactory_OfficialError_RateLimitLlm2h),
        "rate_limit_llm_24h" =>
            new DynamicLocaleKey(LocaleKey.KernelMixinFactory_OfficialError_RateLimitLlm24h),
        "rate_limit_expensive_model_5h" =>
            new DynamicLocaleKey(LocaleKey.KernelMixinFactory_OfficialError_5HourQuotaLimitExceeded),
        "rate_limit_expensive_model_7d" =>
            new DynamicLocaleKey(LocaleKey.KernelMixinFactory_OfficialError_7DayQuotaLimitExceeded),

        _ => null
    };

    private sealed class CustomRequestHeadersHandler(
        KeyValuePair<string, string>[] headers,
        HttpMessageHandler innerHandler
    ) : DelegatingHandler(innerHandler)
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ApplyHeaders(request);
            return base.Send(request, cancellationToken);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ApplyHeaders(request);
            return base.SendAsync(request, cancellationToken);
        }

        private void ApplyHeaders(HttpRequestMessage request)
        {
            foreach (var header in headers)
            {
                request.Headers.Remove(header.Key);
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                if (string.Equals(header.Key, "User-Agent", StringComparison.OrdinalIgnoreCase))
                {
                    request.Options.Set(NetworkExtension.CustomUserAgentOptionKey, true);
                }
            }
        }
    }
}
