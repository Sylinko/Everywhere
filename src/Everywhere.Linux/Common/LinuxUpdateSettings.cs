using System.Text.Json;
using System.Text.Json.Nodes;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Configuration.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace Everywhere.Linux.Common;

/// <summary>
/// Reads the application's update and network settings without starting observers or persisting migrations.
/// </summary>
public sealed record LinuxUpdateSettings(UpdateChannel Channel, ProxySettings Proxy)
{
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    /// <summary>
    /// Loads only the settings relevant to an explicit terminal update, applying pending pure-JSON migrations in memory.
    /// </summary>
    public static LinuxUpdateSettings Load(string path, bool shouldReadChannel = true, bool shouldReadProxy = true)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var channel = UpdateChannel.Unknown;
        var proxy = new ProxySettings(services);

        if (File.Exists(path))
        {
            var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: DocumentOptions) as JsonObject ??
                throw new InvalidDataException("Expected a settings object.");

            SettingsInitializer.MigrateJsonInMemory(root);

            if ((shouldReadChannel || shouldReadProxy) && root["Common"] is not null and not JsonObject)
            {
                throw new InvalidDataException("Invalid common settings section.");
            }

            var commonObject = root["Common"] as JsonObject;
            if (shouldReadChannel && commonObject is not null && commonObject.TryGetPropertyValue("UpdateChannel", out var channelNode))
            {
                channel = ParseUpdateChannel(channelNode);
            }

            if (shouldReadProxy && commonObject is not null && commonObject.TryGetPropertyValue("Proxy", out var proxyNode))
            {
                if (proxyNode is not null and not JsonObject)
                {
                    throw new InvalidDataException("Invalid proxy settings section.");
                }

                if (proxyNode is JsonObject proxyObject)
                {
                    var binder = new SettingsPatchBinder();
                    binder.Patch(proxyObject, proxy);
                    if (binder.Diagnostics.Any(static diagnostic =>
                            diagnostic.Kind != SettingsEngineDiagnosticKind.UnknownMember &&
                            diagnostic.Severity >= SettingsEngineDiagnosticSeverity.Warning) ||
                        !Enum.IsDefined(proxy.Mode))
                    {
                        throw new InvalidDataException("Invalid saved proxy settings. Correct them in Everywhere before retrying.");
                    }
                }
            }
        }

        return new LinuxUpdateSettings(SoftwareUpdater.ResolveUpdateChannel(channel), proxy);
    }

    private static UpdateChannel ParseUpdateChannel(JsonNode? node)
    {
        if (node is null)
        {
            return UpdateChannel.Unknown;
        }

        if (node is not JsonValue value)
        {
            throw new InvalidDataException("Invalid saved update channel setting. Correct it in Everywhere before retrying.");
        }

        if (value.TryGetValue<string>(out var channelName) &&
            Enum.TryParse<UpdateChannel>(channelName, ignoreCase: true, out var parsed) &&
            Enum.IsDefined(parsed))
        {
            return parsed;
        }

        if (value.TryGetValue<int>(out var channelInt) && Enum.IsDefined((UpdateChannel)channelInt))
        {
            return (UpdateChannel)channelInt;
        }

        throw new InvalidDataException("Invalid saved update channel setting. Correct it in Everywhere before retrying.");
    }
}
