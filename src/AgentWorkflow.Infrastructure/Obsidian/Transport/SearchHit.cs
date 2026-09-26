using System.Text.Json;

namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

// Result is note-controlled; an unreadable one (Undefined) keeps its filename so no hit is lost.
public sealed record SearchHit(string Filename, JsonElement Result)
{
    public bool IsReadable => Result.ValueKind != JsonValueKind.Undefined;

    // Unreadable result's string values at any depth, so callers can still find what it names.
    public IReadOnlyList<string> Strings { get; init; } = [];

    // Unbounded reader depth only to skip a result; each result is then parsed alone under the default depth limit.
    internal static IReadOnlyList<SearchHit> ParseAll(ReadOnlyMemory<byte> json)
    {
        var reader = new Utf8JsonReader(json.Span, new JsonReaderOptions { MaxDepth = int.MaxValue });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
        {
            throw new InvalidOperationException("Search did not return an array.");
        }

        var hits = new List<SearchHit>();
        while (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
        {
            hits.Add(ParseHit(json, ref reader));
        }

        return reader.TokenType == JsonTokenType.EndArray ? hits : throw new InvalidOperationException("Search hit is not an object.");
    }

    private static SearchHit ParseHit(ReadOnlyMemory<byte> json, ref Utf8JsonReader reader)
    {
        string? filename = null;
        (JsonElement Value, IReadOnlyList<string> Strings) result = default;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var isFilename = reader.ValueTextEquals("filename"u8);
            var isResult = reader.ValueTextEquals("result"u8);
            reader.Read();
            if (isFilename && reader.TokenType == JsonTokenType.String)
            {
                filename = reader.GetString();
            }

            var start = (int)reader.TokenStartIndex;
            reader.Skip();
            if (isResult)
            {
                result = Bounded(json[start..(int)reader.BytesConsumed]);
            }
        }

        return new(filename ?? throw new InvalidOperationException("Search hit has no filename."), result.Value) { Strings = result.Strings ?? [] };
    }

    private static (JsonElement Value, IReadOnlyList<string> Strings) Bounded(ReadOnlyMemory<byte> value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            return (document.RootElement.Clone(), []);
        }
        catch (JsonException)
        {
            return (default, StringsIn(value.Span));
        }
    }

    private static List<string> StringsIn(ReadOnlySpan<byte> value)
    {
        var reader = new Utf8JsonReader(value, new JsonReaderOptions { MaxDepth = int.MaxValue });
        var strings = new List<string>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                strings.Add(reader.GetString()!);
            }
        }

        return strings;
    }
}
