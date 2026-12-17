namespace AgentWorkflow.Core.Tests;

// The `criteria` part as stored: a list of {id, text} maps.
public static class CriteriaField
{
    public const string Key = "criteria";

    public static List<object?> Of(params (string Id, string Text)[] entries) =>
        [.. entries.Select(e => (object?)new Dictionary<string, object?> { ["id"] = e.Id, ["text"] = e.Text })];

    public static List<object?> Numbered(int count) => Of([.. Enumerable.Range(1, count).Select(n => ($"AC{n}", $"criterion {n}"))]);

    public static List<(string Id, string Text)> Read(ItemSnapshot item) =>
        item.Fields.GetValueOrDefault(Key) is IEnumerable<object?> list
            ? [.. list.Select(e => e switch
            {
                IReadOnlyDictionary<string, object?> r => ((string)r["id"]!, (string)r["text"]!),
                IDictionary<string, object?> d => ((string)d["id"]!, (string)d["text"]!),
                _ => throw new InvalidOperationException("criteria entry is not a map"),
            })]
            : [];
}
