using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Definitions;

/// <summary>
/// The keys a workflow file may hold, by the place they are written. The loader validates against these lists and
/// docs/workflow-reference.md documents each entry. Removed keys are not listed.
/// </summary>
public static class ProductYamlKeywords
{
    /// <summary>Keys at the root of the document.</summary>
    public static IReadOnlyList<string> Meta { get; } =
        ["id", "definition-readers", "operators", "roles", "parts", "label", "role-sets", "actions", "types", "version", "links", "path-sets", "cascade"];

    /// <summary>Keys of <c>types.&lt;type&gt;</c>.</summary>
    public static IReadOnlyList<string> Type { get; } =
        ["description", "display", "id-format", "root", "file-scope", "initial", "states", "shared", "create", "derived", "holds", "parts"];

    /// <summary>Keys of a state.</summary>
    public static IReadOnlyList<string> State { get; } = ["description", "satisfies-dependencies", "satisfies-siblings", "context", "output", "as", "actions"];

    /// <summary>Keys of an action or action template.</summary>
    public static IReadOnlyList<string> Action { get; } =
        ["description", "roles", "to", "uses", "if", "lease", "before", "after", "when", "return-to", "output", "effects", "side", "when-blocked", "do", "on", "as"];

    /// <summary>Keys of a <c>links:</c> entry.</summary>
    public static IReadOnlyList<string> Link { get; } = ["name", "sources", "targets", "cardinality", "cycles", "inverse", "if"];

    /// <summary>Keys of the <c>for</c> form of a <c>shared:</c> entry, beside <c>in</c>.</summary>
    public static IReadOnlyList<string> SharedFor { get; } = ["for", "roles", "except", "if", "do"];

    /// <summary>Keys of an entry of a link's <c>if:</c>.</summary>
    public static IReadOnlyList<string> LinkGuard { get; } = ["command", "inputs", "on"];

    /// <summary>Keys of an <c>output:</c>.</summary>
    public static IReadOnlyList<string> Output { get; } = ["schema", "bind", "resolves", "activities", "ids", "children", ProductYamlLoader.ReviewKey, "link-targets"];

    /// <summary>Keys of an <c>effects:</c> entry.</summary>
    public static IReadOnlyList<string> Effect { get; } = ["target", "types", "states", "set", "record", "fire", "relation", "named"];

    /// <summary>Guard names an <c>if:</c> may hold.</summary>
    public static IReadOnlyList<string> Guard { get; } =
    [
        "parent-in", "children", "iterations", "scope-within", "scope-outside", "holds", "sections-present", "fields-present", "lease-claimed-by", "lease-free",
        "no-unresolved",
    ];

    /// <summary>The <c>aw-</c> keywords the root of a part's schema may carry.</summary>
    public static IReadOnlyList<string> Part { get; } = [.. PartVocabulary.Readers.Keys];

    /// <summary>Every keyword of the lists above, once.</summary>
    public static IReadOnlyList<string> All { get; } =
        [.. Meta.Concat(Type).Concat(State).Concat(Action).Concat(Link).Concat(SharedFor).Concat(LinkGuard).Concat(Output).Concat(Effect).Concat(Guard).Concat(Part).Distinct(StringComparer.Ordinal)];
}
