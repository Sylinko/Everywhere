using System.Text.Json;
using System.Text.Json.Serialization;
using Everywhere.AI;
using Everywhere.Collections;

namespace Everywhere.Cloud;

/// <summary>
/// Source-generated payload for <c>GET /catalog/v1/presets</c>.
/// </summary>
public sealed record CloudPresetCatalogSnapshot
{
    [JsonPropertyName("version")]
    public int Version { get; init; }

    [JsonPropertyName("generated_at")]
    public string? GeneratedAt { get; init; }

    [JsonPropertyName("providers")]
    public Dictionary<string, CloudPresetProvider>? Providers { get; init; }
}

public sealed record CloudPresetProvider
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("catalog_source")]
    public string? CatalogSource { get; init; }

    [JsonPropertyName("hidden")]
    public bool? Hidden { get; init; }

    [JsonPropertyName("name")]
    [JsonConverter(typeof(DisplayLocaleKeyJsonConverter))]
    public IDynamicLocaleKey? Name { get; init; }

    [JsonPropertyName("group_id")]
    public string? GroupId { get; init; }

    [JsonPropertyName("group_name")]
    [JsonConverter(typeof(DisplayLocaleKeyJsonConverter))]
    public IDynamicLocaleKey? GroupName { get; init; }

    [JsonPropertyName("variant_name")]
    [JsonConverter(typeof(DisplayLocaleKeyJsonConverter))]
    public IDynamicLocaleKey? VariantName { get; init; }

    [JsonPropertyName("search_keywords")]
    public ValueArray<string>? SearchKeywords { get; init; }

    [JsonPropertyName("light_icon_url")]
    public string? LightIconUrl { get; init; }

    [JsonPropertyName("dark_icon_url")]
    public string? DarkIconUrl { get; init; }

    [JsonPropertyName("api")]
    public string? Api { get; init; }

    [JsonPropertyName("website_url")]
    public string? WebsiteUrl { get; init; }

    [JsonPropertyName("api_key_url")]
    public string? ApiKeyUrl { get; init; }

    [JsonPropertyName("doc")]
    public string? Doc { get; init; }

    [JsonPropertyName("schema")]
    public string? Schema { get; init; }

    [JsonPropertyName("openai_reasoning_toggle_format")]
    public string? OpenAIReasoningToggleFormat { get; init; }

    [JsonPropertyName("badge")]
    [JsonConverter(typeof(DisplayLocaleKeyJsonConverter))]
    public IDynamicLocaleKey? Badge { get; init; }

    [JsonPropertyName("order")]
    public int? Order { get; init; }

    [JsonPropertyName("client_version")]
    public string? ClientVersion { get; init; }

    [JsonPropertyName("models")]
    public Dictionary<string, CloudPresetModel>? Models { get; init; }
}

/// <summary>
/// Cloud preset model entry extending the shared <see cref="RemoteCatalogModel"/> metadata fields
/// with per-model protocol, routing, specialization, and client-version gates.
/// </summary>
public sealed record CloudPresetModel : RemoteCatalogModel
{
    [JsonPropertyName("deprecation_date")]
    public string? DeprecationDate { get; init; }

    [JsonPropertyName("icon_url")]
    public string? IconUrl { get; init; }

    [JsonPropertyName("schema")]
    public string? Schema { get; init; }

    [JsonPropertyName("api")]
    public string? Api { get; init; }

    [JsonPropertyName("openai_reasoning_toggle_format")]
    public string? OpenAIReasoningToggleFormat { get; init; }

    [JsonPropertyName("is_default")]
    public bool? IsDefault { get; init; }

    [JsonPropertyName("specializations")]
    public ValueArray<string>? Specializations { get; init; }

    [JsonPropertyName("client_version")]
    public string? ClientVersion { get; init; }
}

public sealed record CloudPresetCatalogCacheEnvelope(
    int Version,
    string? ETag,
    CloudPresetCatalogSnapshot Catalog
);

/// <summary>
/// Reads either a literal string (<see cref="DirectLocaleKey"/>) or a locale-to-string object
/// (<see cref="JsonDynamicLocaleKey"/>) without runtime reflection.
/// </summary>
internal sealed class DisplayLocaleKeyJsonConverter : JsonConverter<IDynamicLocaleKey?>
{
    public override IDynamicLocaleKey? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.String:
                var literal = reader.GetString();
                return string.IsNullOrWhiteSpace(literal) ? null : new DirectLocaleKey(literal);
            case JsonTokenType.StartObject:
                var map = new JsonDynamicLocaleKey();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName)
                    {
                        throw new JsonException("Expected locale key property name.");
                    }

                    var locale = reader.GetString();
                    if (!reader.Read())
                    {
                        throw new JsonException("Unexpected end of localized text object.");
                    }

                    if (reader.TokenType == JsonTokenType.String)
                    {
                        var text = reader.GetString();
                        if (!string.IsNullOrWhiteSpace(locale) && !string.IsNullOrWhiteSpace(text))
                        {
                            map[locale] = text;
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }
                }

                return map.Count > 0 ? map : null;
            default:
                throw new JsonException($"Unexpected token {reader.TokenType} for localized text.");
        }
    }

    public override void Write(Utf8JsonWriter writer, IDynamicLocaleKey? value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case DirectLocaleKey direct:
                writer.WriteStringValue(direct.Key.ToString());
                break;
            case JsonDynamicLocaleKey localized:
                writer.WriteStartObject();
                foreach (var (locale, text) in localized)
                {
                    writer.WriteString(locale, text);
                }

                writer.WriteEndObject();
                break;
            default:
                writer.WriteStringValue(value.ToString());
                break;
        }
    }
}

[JsonSourceGenerationOptions(Converters = [
    typeof(ValueArrayJsonConverter<string>),
    typeof(ValueArrayJsonConverter<RemoteCatalogReasoningOption>),
    typeof(ValueArrayJsonConverter<RemoteCatalogCostTier>)])]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(RemoteCatalogReasoningOption[]))]
[JsonSerializable(typeof(RemoteCatalogCostTier[]))]
[JsonSerializable(typeof(CloudPresetCatalogSnapshot))]
[JsonSerializable(typeof(CloudPresetCatalogCacheEnvelope))]
public sealed partial class CloudPresetCatalogJsonContext : JsonSerializerContext;
