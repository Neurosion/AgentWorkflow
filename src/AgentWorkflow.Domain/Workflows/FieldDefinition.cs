using System.Text.RegularExpressions;

namespace AgentWorkflow.Domain.Workflows;

public enum FieldType
{
    Text,
    Number,
    Flag,
}

// A workflow-declared scalar stored as a frontmatter key on every item. Workflows read it in expressions and
// queries and set it with an effect; no code names it.
public sealed partial record FieldDefinition(string Name, FieldType Type)
{
    // Keys the store or the engine already owns; a custom field may not shadow them.
    public static IReadOnlySet<string> Reserved { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "id", "type", "parent", "title", "status", "state", "lease", "owner", "expires", "priority", "assignee", "scope", "origin",
        "tags", "activities", "transitions", "next-child", "migration", "children", "siblings", "output", "target", "item",
    };

    public static bool IsValidName(string name) => NamePattern().IsMatch(name);

    [GeneratedRegex("^[a-z][a-z0-9-]*$")]
    private static partial Regex NamePattern();
}
