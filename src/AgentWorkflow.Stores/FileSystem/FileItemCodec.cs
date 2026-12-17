using System.Buffers.Binary;
using System.Collections;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Stores.FileSystem;

// File format: {"state":"...","fields":{...}}. Token = first 8 bytes (big-endian) of SHA-256 of the file bytes,
// because the frozen ItemSnapshot.Token is a long; 64 bits keeps accidental collisions negligible.
internal static class FileItemCodec
{
    public static long TokenOf(byte[] bytes) =>
        BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(bytes));

    public static Outcome<ItemSnapshot> Decode(string id, byte[] bytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Object)
                return Corrupt(id, "missing state/fields");
            var map = (Dictionary<string, object?>)Map(fields)!;
            return new Outcome<ItemSnapshot>.Ok(new ItemSnapshot(id, state.GetString()!, map, TokenOf(bytes)));
        }
        catch (JsonException e)
        {
            return Corrupt(id, e.Message);
        }
    }

    public static Outcome<byte[]> Encode(string state, IReadOnlyDictionary<string, object?> fields)
    {
        try
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteString("state", state);
                w.WritePropertyName("fields");
                WriteObject(w, fields);
                w.WriteEndObject();
            }
            return new Outcome<byte[]>.Ok(ms.ToArray());
        }
        catch (NotSupportedException e)
        {
            return Outcome<byte[]>.Fail("invalid-value", e.Message);
        }
    }

    private static Outcome<ItemSnapshot> Corrupt(string id, string why) =>
        Outcome<ItemSnapshot>.Fail("corrupt-item", $"Item '{id}' file is corrupt: {why}");

    internal static object? Map(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => Map(p.Value), StringComparer.Ordinal),
        JsonValueKind.Array => e.EnumerateArray().Select(Map).ToList(),
        JsonValueKind.Number => e.TryGetInt64(out var l) ? (object)l : e.GetDouble(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private static void WriteObject(Utf8JsonWriter w, IEnumerable<KeyValuePair<string, object?>> pairs)
    {
        w.WriteStartObject();
        foreach (var (k, v) in pairs)
        {
            w.WritePropertyName(k);
            WriteValue(w, v);
        }
        w.WriteEndObject();
    }

    internal static void WriteValue(Utf8JsonWriter w, object? v)
    {
        switch (v)
        {
            case null: w.WriteNullValue(); break;
            case string s: w.WriteStringValue(s); break;
            case bool b: w.WriteBooleanValue(b); break;
            case long or int or short or sbyte or byte or ushort or uint:
                w.WriteNumberValue(Convert.ToInt64(v, CultureInfo.InvariantCulture)); break;
            case double or float or decimal:
                WriteDouble(w, Convert.ToDouble(v, CultureInfo.InvariantCulture)); break;
            case IEnumerable<KeyValuePair<string, object?>> obj: WriteObject(w, obj); break;
            case IDictionary d when d.Keys.OfType<string>().Count() == d.Count:
                WriteObject(w, d.Cast<DictionaryEntry>().Select(x => new KeyValuePair<string, object?>((string)x.Key, x.Value))); break;
            case IEnumerable list:
                w.WriteStartArray();
                foreach (var x in list) WriteValue(w, x);
                w.WriteEndArray();
                break;
            default: throw new NotSupportedException($"Unsupported field value type {v.GetType().Name}.");
        }
    }

    // A double must stay a double on read-back: keep a fraction marker so 1.0 does not become long 1.
    private static void WriteDouble(Utf8JsonWriter w, double d)
    {
        if (!double.IsFinite(d)) throw new NotSupportedException("Non-finite double is not representable in JSON.");
        var text = d.ToString("R", CultureInfo.InvariantCulture);
        w.WriteRawValue(text.AsSpan().IndexOfAny('.', 'E', 'e') >= 0 ? text : text + ".0");
    }
}
