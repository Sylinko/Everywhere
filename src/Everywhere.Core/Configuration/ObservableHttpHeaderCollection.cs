using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Everywhere.Common;

namespace Everywhere.Configuration;

/// <summary>
/// Stores the original HTTP header entries, including invalid entries loaded from settings.
/// Only the first valid entry for each case-insensitive name is used on the wire.
/// </summary>
[SettingsSerializedSubtree]
[JsonConverter(typeof(ObservableHttpHeaderCollectionJsonConverter))]
public sealed class ObservableHttpHeaderCollection : ObservableCollection<ObservableKeyValuePair<string, string>>
{
    /// <summary>
    /// Gets the first error among committed entries, or <see langword="null"/> if all headers are valid.
    /// The summary and the effective headers are updated before <see cref="EntriesChanged"/> is raised.
    /// </summary>
    public IDynamicLocaleKey? FirstErrorKey { get; private set; }

    /// <summary>
    /// Raised when entries are inserted, removed, replaced, or edited in place.
    /// </summary>
    public event EventHandler? EntriesChanged;

    private readonly Dictionary<string, ObservableKeyValuePair<string, string>> _owners = new(StringComparer.OrdinalIgnoreCase);
    private volatile FrozenDictionary<string, string> _effectiveHeaders = FrozenDictionary<string, string>.Empty;

    /// <summary>
    /// Returns a stable snapshot for background requests, independent of further edits to the settings.
    /// </summary>
    public IReadOnlyDictionary<string, string> GetEffectiveHeaders() => _effectiveHeaders;

    /// <summary>
    /// Checks whether another effective header already uses the given name, ignoring case.
    /// </summary>
    /// <param name="name">The name being validated.</param>
    /// <param name="entry">The entry being edited, or <see langword="null"/> for a new header.</param>
    public bool IsDuplicate(string name, ObservableKeyValuePair<string, string>? entry)
    {
        return _owners.TryGetValue(name, out var owner) && !ReferenceEquals(owner, entry);
    }

    /// <summary>
    /// Checks names and values against the same request-header parser used by the transport.
    /// The two error keys identify the individual fields in the editor.
    /// </summary>
    public static (string? NameError, string? ValueError) GetFieldErrors(string name, string value, bool isDuplicate)
    {
        using var request = new HttpRequestMessage();
        var nameError = name switch
        {
            "" => LocaleKey.ValidationErrorMessage_Required,
            _ when name.Contains(' ') => LocaleKey.HttpHeaderEditor_NoSpaces,
            _ when !request.Headers.TryAddWithoutValidation(name, []) => LocaleKey.HttpHeaderEditor_InvalidName,
            _ => null
        };

        if (string.IsNullOrWhiteSpace(value))
        {
            return (nameError, LocaleKey.ValidationErrorMessage_Required);
        }

        // The application's HTTP transport uses ASCII for request header values.
        if (value.Any(static ch => ch != '\t' && ch is < ' ' or > '~'))
        {
            return (nameError, LocaleKey.HttpHeaderEditor_InvalidValue);
        }

        if (nameError is null)
        {
            try
            {
                request.Headers.Add(name, value);
            }
            catch (FormatException)
            {
                return (null, LocaleKey.HttpHeaderEditor_InvalidValue);
            }
        }

        if (isDuplicate && nameError is null)
        {
            return (LocaleKey.ValidationErrorMessage_DuplicateKey, null);
        }

        return (nameError, null);
    }

    /// <inheritdoc />
    protected override void ClearItems()
    {
        foreach (var entry in this)
        {
            entry.PropertyChanged -= HandleEntryChanged;
        }

        base.ClearItems();
    }

    /// <inheritdoc />
    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Move)
        {
            if (e.OldItems is not null)
            {
                foreach (ObservableKeyValuePair<string, string> entry in e.OldItems)
                {
                    entry.PropertyChanged -= HandleEntryChanged;
                }
            }

            if (e.NewItems is not null)
            {
                foreach (ObservableKeyValuePair<string, string> entry in e.NewItems)
                {
                    entry.PropertyChanged += HandleEntryChanged;
                }
            }
        }

        UpdateValidation();
        base.OnCollectionChanged(e);
        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void HandleEntryChanged(object? sender, PropertyChangedEventArgs e)
    {
        UpdateValidation();
        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateValidation()
    {
        _owners.Clear();
        FirstErrorKey = null;
        foreach (var entry in this)
        {
            var (nameError, valueError) = GetFieldErrors(entry.Key, entry.Value, _owners.ContainsKey(entry.Key));
            if ((nameError ?? valueError) is { } error)
            {
                FirstErrorKey ??= new DynamicLocaleKey(error);
                continue;
            }

            _owners.Add(entry.Key, entry);
        }

        _effectiveHeaders = _owners.ToFrozenDictionary(pair => pair.Key, pair => pair.Value.Value, StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Preserves the settings object's original property names and values. Transport filtering belongs at request creation.
/// </summary>
public sealed class ObservableHttpHeaderCollectionJsonConverter : JsonConverter<ObservableHttpHeaderCollection>
{
    /// <inheritdoc />
    public override ObservableHttpHeaderCollection Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return [];
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException($"Expected JSON object for HTTP headers, got {reader.TokenType}.");
        }

        var collection = new ObservableHttpHeaderCollection();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return collection;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException($"Expected property name in HTTP headers object, got {reader.TokenType}.");
            }

            var key = reader.GetString() ?? string.Empty;
            if (!reader.Read())
            {
                throw new JsonException("Unexpected end of JSON while reading HTTP header value.");
            }

            var value = reader.TokenType switch
            {
                JsonTokenType.String => reader.GetString() ?? string.Empty,
                JsonTokenType.Null => string.Empty,
                _ => throw new JsonException($"Expected string value for HTTP header '{key}', got {reader.TokenType}.")
            };

            collection.Add(new ObservableKeyValuePair<string, string>(key, value));
        }

        throw new JsonException("Unexpected end of JSON while reading HTTP headers object.");
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, ObservableHttpHeaderCollection value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var entry in value)
        {
            writer.WriteString(entry.Key, entry.Value);
        }

        writer.WriteEndObject();
    }
}
