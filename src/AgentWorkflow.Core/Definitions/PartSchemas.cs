using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Definitions;

// Load-time checks of part schemas and the evaluator PartSet uses at run time, both over the one JSON Schema library (OutputSchema).
internal static class PartSchemas
{
    public static readonly Func<object?, IReadOnlyDictionary<string, object?>, IReadOnlyList<string>> Validate = (value, schema) => OutputSchema.Problems(value, schema);

    // First problem of a part schema, or null: the schema itself (OutputSchema.LintPart), then what the metaschema cannot see:
    // a property an aw- keyword names must be a property of the array's entries.
    public static string? Problem(IReadOnlyDictionary<string, object?> schema)
    {
        if (OutputSchema.LintPart(schema) is { } bad) return bad;
        var entries = EntryProperties(schema);
        string? Missing(string keyword, string? property) =>
            property is null || entries?.Contains(property) == true
                ? null
                : $"$.{keyword}: '{property}' is not a property of the entries (items.properties).";
        if (Missing(PartKey.Keyword, PartKey.Read(schema)?.Property) is { } key) return key;
        if (PartMint.Read(schema) is { } mint && (Missing(PartMint.Keyword, mint.Key) ?? Missing(PartMint.Keyword, mint.Shorthand)) is { } minted) return minted;
        foreach (var op in PartEdit.Read(schema).Modes.Values.Where(o => o.Name is PartOperator.Upsert or PartOperator.ReplaceBy))
            if (Missing(PartEdit.Keyword, op.UpsertBy) is { } upsert) return upsert;
        return null;
    }

    private static HashSet<string>? EntryProperties(IReadOnlyDictionary<string, object?> schema) =>
        schema.GetValueOrDefault("items") is IReadOnlyDictionary<string, object?> items && items.GetValueOrDefault("properties") is IReadOnlyDictionary<string, object?> props
            ? [.. props.Keys]
            : null;
}
