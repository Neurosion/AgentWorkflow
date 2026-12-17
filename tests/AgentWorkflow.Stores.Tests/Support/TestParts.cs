namespace AgentWorkflow.Stores.Tests;

// Part definitions and Obsidian layouts for store tests, built as the loader would hand them over.
public static class TestParts
{
    public static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    public static PartDefinition Section(string name, string title) =>
        new(name, D(("type", "string"), ("contentMediaType", "text/plain"), ("title", title)));

    public static PartDefinition Criteria() => new("criteria", D(
        ("title", "Acceptance Criteria"),
        ("type", "array"),
        ("items", D(("type", "object"), ("required", new List<object?> { "id", "text" }),
            ("properties", D(("id", D(("type", "string"))), ("text", D(("type", "string"))))))),
        ("aw-key", "id"),
        ("aw-mint", D(("key", "id"), ("prefix", "AC"), ("shorthand", "text")))));

    public static PartDefinition Plain(string name, string type = "string") => new(name, D(("type", type)));

    public static PartLayout Layout(params PartDefinition[] parts) => new(parts);

    public static ObsidianLayout Obsidian(params PartDefinition[] parts) => ObsidianLayout.Plan(Layout(parts)).Value.Layout;

    public static ObsidianLayout Notes => Obsidian(Section("plan", "Plan"), Section("notes", "Notes"), Section("done", "Done"), Criteria());
}
