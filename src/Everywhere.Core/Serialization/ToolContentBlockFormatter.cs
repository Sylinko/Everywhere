using System.Text.Json;
using Everywhere.Harness;
using MessagePack;
using MessagePack.Formatters;

namespace Everywhere.Serialization;

/// <summary>
/// MessagePack formatter for <see cref="ToolContentBlock"/>.
/// </summary>
public sealed class ToolContentBlockFormatter : IMessagePackFormatter<ToolContentBlock?>
{
    public void Serialize(ref MessagePackWriter writer, ToolContentBlock? value, MessagePackSerializerOptions options)
    {
        if (value is null) throw new MessagePackSerializationException("A result cannot contain a null block.");

        writer.WriteArrayHeader(2);
        switch (value)
        {
            case ToolContentBlock.Text text:
            {
                writer.Write((int)ToolContentBlockKind.Text);
                writer.Write(text.Value);
                break;
            }
            case ToolContentBlock.File file:
            {
                writer.Write((int)ToolContentBlockKind.File);
                writer.Write(file.Index);
                break;
            }
            case ToolContentBlock.Uri uri:
            {
                writer.Write((int)ToolContentBlockKind.Uri);
                writer.WriteArrayHeader(2);
                writer.Write(uri.Address);
                writer.Write(uri.MediaType);
                break;
            }
            case ToolContentBlock.Json json:
            {
                writer.Write((int)ToolContentBlockKind.Json);
                options.Resolver.GetFormatterWithVerify<JsonElement>().Serialize(ref writer, json.Value, options);
                break;
            }
            case ToolContentBlock.SpillOutput spill:
            {
                writer.Write((int)ToolContentBlockKind.SpillOutput);
                writer.WriteArrayHeader(7);
                writer.Write(spill.RelativePath);
                writer.Write(spill.Description);
                writer.Write(spill.HeadPreview);
                writer.Write(spill.TailPreview);
                writer.Write(spill.TotalBytes);
                writer.Write(spill.TotalChars);
                writer.Write((int)spill.RetentionMode);
                break;
            }
            default:
            {
                throw new MessagePackSerializationException($"Unregistered tool block: {value.GetType().Name}.");
            }
        }
    }

    public ToolContentBlock Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
    {
        var count = reader.ReadArrayHeader();
        if (count < 2) throw new MessagePackSerializationException("A tool block needs a type and a value.");

        var type = (ToolContentBlockKind)reader.ReadInt32();
        ToolContentBlock block = type switch
        {
            ToolContentBlockKind.Text => new ToolContentBlock.Text(
                reader.ReadString() ?? throw new MessagePackSerializationException("Missing block text.")),
            ToolContentBlockKind.File => new ToolContentBlock.File(reader.ReadInt32()),
            ToolContentBlockKind.Uri => ReadUri(ref reader),
            ToolContentBlockKind.Json => new ToolContentBlock.Json(
                options.Resolver.GetFormatterWithVerify<JsonElement>().Deserialize(ref reader, options)),
            ToolContentBlockKind.SpillOutput => ReadSpillOutput(ref reader),
            _ => SkipUnknownBlock(ref reader)
        };

        // Older blocks may carry protocol details and typed properties after the value.
        for (var i = 2; i < count; i++)
        {
            reader.Skip();
        }

        return block;
    }

    private static ToolContentBlock.Uri ReadUri(ref MessagePackReader reader)
    {
        if (reader.ReadArrayHeader() != 2) throw new MessagePackSerializationException("Invalid URI block.");
        var address = reader.ReadString() ?? throw new MessagePackSerializationException("Missing block URI.");
        return new ToolContentBlock.Uri(address, reader.ReadString());
    }

    private static ToolContentBlock.SpillOutput ReadSpillOutput(ref MessagePackReader reader)
    {
        var length = reader.ReadArrayHeader();
        if (length < 7) throw new MessagePackSerializationException("Invalid spill output block.");
        var relativePath = reader.ReadString() ?? throw new MessagePackSerializationException("Missing spill relative path.");
        var description = reader.ReadString() ?? string.Empty;
        var headPreview = reader.ReadString() ?? string.Empty;
        var tailPreview = reader.ReadString() ?? string.Empty;
        var totalBytes = reader.ReadInt64();
        var totalChars = reader.ReadInt64();
        var retentionMode = (ToolOutputRetentionMode)reader.ReadInt32();
        for (var i = 7; i < length; i++)
        {
            reader.Skip();
        }

        return new ToolContentBlock.SpillOutput(
            relativePath,
            description,
            headPreview,
            tailPreview,
            totalBytes,
            totalChars,
            retentionMode);
    }

    private static ToolContentBlock.Text SkipUnknownBlock(ref MessagePackReader reader)
    {
        reader.Skip();
        return new ToolContentBlock.Text(string.Empty);
    }
}
