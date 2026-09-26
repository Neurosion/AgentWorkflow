using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

// Spec → plugin JsonLogic pre-filter over {frontmatter, tags, path}. The pre-filter may over-match, never
// under-match; the reader re-checks every result with IsSatisfiedBy. Values enter only as JSON literals.
public sealed partial class JsonLogicTranslator(ProviderCapabilities capabilities, string notesFolder)
{
    private static readonly Dictionary<string, string> Scalars = new(StringComparer.Ordinal)
    {
        [WorkItemFields.Type.Name] = $"frontmatter.{NoteKeys.Type}",
        [WorkItemFields.Status.Name] = $"frontmatter.{NoteKeys.Status}",
        [WorkItemFields.Title.Name] = $"frontmatter.{NoteKeys.Title}",
        [WorkItemFields.Owner.Name] = $"frontmatter.{NoteKeys.Lease}.{NoteKeys.Owner}",
    };

    // Legacy notes: no `type`, so their items are found by this search instead of the translated one.
    public static JsonNode LegacyNotes { get; } = Not(Var($"frontmatter.{NoteKeys.Type}"));

    // Returns each note's raw parent value (the plugin keeps truthy results only).
    public static JsonNode ParentLinks { get; } = Var($"frontmatter.{NoteKeys.Parent}");

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex PlainKey();

    public Outcome<JsonNode> Translate(ISpecification<WorkItem> spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var unsupported = capabilities.Check(spec);
        if (unsupported.Count > 0)
        {
            return Outcome.Fail<JsonNode>(unsupported);
        }

        var unknown = new List<Violation>();
        var (node, _) = Node(spec, unknown);
        return unknown.Count > 0 ? Outcome.Fail<JsonNode>(unknown) : Outcome.Ok(node);
    }

    // Exact = matches precisely the notes the spec accepts; only exact nodes may be negated.
    private (JsonNode Node, bool Exact) Node(ISpecification<WorkItem> spec, List<Violation> unknown) => spec switch
    {
        FieldEquals<WorkItem> f => Field(f.Field.Name, [f.Value]),
        FieldIn<WorkItem> f => Field(f.Field.Name, f.Values),
        TagContains t => (Op("in", JsonValue.Create(t.Tag), Var("tags")), false),
        And<WorkItem> a => Combine("and", a.Children, true, unknown),
        Or<WorkItem> o => Combine("or", o.Children, false, unknown),
        Not<WorkItem> n => Node(n.Child, unknown) is (var child, true) ? (Not(child), true) : (Any, false),
        RelationTo r => (Relation(r), false),
        SectionMatches => (Any, false),
        _ => Unknown(spec, unknown),
    };

    private (JsonNode, bool) Combine(string op, IReadOnlyList<ISpecification<WorkItem>> children, bool empty, List<Violation> unknown)
    {
        if (children.Count == 0)
        {
            return (JsonValue.Create(empty), true);
        }

        var nodes = children.Select(c => Node(c, unknown)).ToList();
        return (Op(op, [.. nodes.Select(n => n.Node)]), nodes.All(n => n.Exact));
    }

    private (JsonNode, bool) Field(string field, IReadOnlyList<string> values)
    {
        if (Scalars.TryGetValue(field, out var path))
        {
            return (AnyOf(values.Select(v => Op("==", Var(path), JsonValue.Create(v)))), true);
        }

        if (field == WorkItemFields.Id.Name)
        {
            return (AnyOf(values.Select(v => Op("==", Var("path"), JsonValue.Create(Wikilink.TryId(v) is { } id ? NotePaths.PathOf(id, notesFolder) : v)))), true);
        }

        // Stored as "[[id]]" with alias/heading variants: substring over-matches, never misses.
        return field == WorkItemFields.Parent.Name
            ? (AnyOf(values.Select(v => Op("in", JsonValue.Create(v), Var($"frontmatter.{NoteKeys.Parent}")))), false)
            : (Any, false);
    }

    private static JsonNode Relation(RelationTo relation)
    {
        if (relation.Kind == RelationKind.References || !PlainKey().IsMatch(relation.Kind.Value))
        {
            return Any;
        }

        var path = $"frontmatter.{relation.Kind.Value}";
        var target = relation.Target.Value;
        return Op(
            "or",
            Op("in", JsonValue.Create(target), Var(path)),
            Op("some", Var(path), Op("in", JsonValue.Create(target), Var(""))));
    }

    private static (JsonNode, bool) Unknown(ISpecification<WorkItem> spec, List<Violation> unknown)
    {
        unknown.Add(new(ViolationCode.NotSupported, $"Query node '{spec.GetType().Name}' is not supported by this store.", spec.GetType().Name));
        return (Any, false);
    }

    private static JsonNode Any => JsonValue.Create(true);

    private static JsonNode AnyOf(IEnumerable<JsonNode> nodes) => nodes.ToList() is [var single] ? single : Op("or", [.. nodes]);

    private static JsonNode Var(string path) => new JsonObject { ["var"] = path };

    private static JsonNode Not(JsonNode node) => new JsonObject { ["!"] = node };

    private static JsonNode Op(string op, params JsonNode[] args) => new JsonObject { [op] = new JsonArray(args) };
}
