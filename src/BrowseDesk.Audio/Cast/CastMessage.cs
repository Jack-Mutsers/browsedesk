using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BrowseDesk.Audio.Cast;

/// <summary>One message of the Cast v2 protocol (the CastMessage protobuf), always with a JSON string payload.</summary>
public sealed record CastMessage(string SourceId, string DestinationId, string Namespace, string Payload)
{
    public static CastMessage Json(string sourceId, string destinationId, string ns, object payload) =>
        new(sourceId, destinationId, ns, JsonSerializer.Serialize(payload));

    public JsonObject Data()
    {
        try
        {
            return JsonNode.Parse(Payload) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public string? Type => Data()["type"]?.GetValue<string>();
}

/// <summary>
/// Hand-written protobuf codec for CastMessage:
///   1 protocol_version (varint, 0)   2 source_id   3 destination_id   4 namespace
///   5 payload_type (varint, 0 = STRING)   6 payload_utf8.
/// On the wire every message is prefixed with its length as a 4-byte big-endian integer.
/// </summary>
public static class CastMessageCodec
{
    public static byte[] Encode(CastMessage message)
    {
        using var body = new MemoryStream();
        VarintField(body, 1, 0);
        StringField(body, 2, message.SourceId);
        StringField(body, 3, message.DestinationId);
        StringField(body, 4, message.Namespace);
        VarintField(body, 5, 0);
        StringField(body, 6, message.Payload);

        var bytes = new byte[4 + body.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)body.Length);
        body.ToArray().CopyTo(bytes, 4);

        return bytes;
    }

    /// <summary>Decodes a message body (without the length prefix).</summary>
    public static CastMessage Decode(ReadOnlySpan<byte> body)
    {
        var fields = new Dictionary<int, string>();
        var offset = 0;

        while (offset < body.Length)
        {
            var key = ReadVarint(body, ref offset);
            var field = (int)(key >> 3);

            switch (key & 7)
            {
                case 0:
                    ReadVarint(body, ref offset);
                    break;
                case 1:
                    offset += 8;
                    break;
                case 2:
                    var size = (int)ReadVarint(body, ref offset);
                    if (size < 0 || offset + size > body.Length)
                    {
                        throw new CastException("Malformed Cast message.");
                    }

                    fields[field] = Encoding.UTF8.GetString(body.Slice(offset, size));
                    offset += size;
                    break;
                case 5:
                    offset += 4;
                    break;
                default:
                    throw new CastException("Malformed Cast message.");
            }
        }

        return new CastMessage(
            fields.GetValueOrDefault(2, string.Empty),
            fields.GetValueOrDefault(3, string.Empty),
            fields.GetValueOrDefault(4, string.Empty),
            fields.GetValueOrDefault(6, string.Empty));
    }

    private static void VarintField(Stream stream, int field, ulong value)
    {
        Varint(stream, (ulong)(field << 3));
        Varint(stream, value);
    }

    private static void StringField(Stream stream, int field, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Varint(stream, (ulong)((field << 3) | 2));
        Varint(stream, (ulong)bytes.Length);
        stream.Write(bytes);
    }

    private static void Varint(Stream stream, ulong value)
    {
        while (value > 0x7F)
        {
            stream.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }

        stream.WriteByte((byte)value);
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int offset)
    {
        ulong value = 0;
        var shift = 0;
        byte current;

        do
        {
            if (offset >= data.Length || shift > 63)
            {
                throw new CastException("Malformed Cast message.");
            }

            current = data[offset++];
            value |= (ulong)(current & 0x7F) << shift;
            shift += 7;
        }
        while ((current & 0x80) != 0);

        return value;
    }
}

public class CastException(string message) : SpeakerException(message);
