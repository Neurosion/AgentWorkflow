using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

// Spec → plugin JsonLogic pre-filter over {frontmatter, path}. The pre-filter may over-match, never
// under-match; the reader re-checks every result with IsSatisfiedBy. Values enter only as JSON literals.
public sealed partial class JsonLogicTranslator(ProviderCapabilities capabilities, string notesFolder)
{
    // Exact only where the mapper reads the frontmatter text verbatim. Owner needs a well-formed lease and
    // a missing title reads as the id, so negating either could drop a match.
    private static readonly Dictionary<string, (string Path, bool Exact)> Scalars = new(StringComparer.Ordinal)
    {
        [WorkItemFields.Type.Name] = ($"frontmatter.{NoteKeys.Type}", true),
        [WorkItemFields.Status.Name] = ($"frontmatter.{NoteKeys.Status}", true),
        [WorkItemFields.Assignee.Name] = ($"frontmatter.{NoteKeys.Assignee}", true),
        [WorkItemFields.Title.Name] = ($"frontmatter.{NoteKeys.Title}", false),
        [WorkItemFields.Owner.Name] = ($"frontmatter.{NoteKeys.Lease}.{NoteKeys.Owner}", false),
    };

    // The mapper substitutes these when the note has no readable value.
    private static readonly HashSet<string> Sentinels = new(StringComparer.Ordinal) { WorkItemNoteMapper.MissingState.Value, NoteAssembler.MissingType.Value };

    // Plain YAML words that resolve to booleans or null (1.2 core and 1.1).
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase) { "y", "n", "yes", "no", "on", "off", "true", "false", "null" };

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
        TagContains t => (IsText(t.Tag) ? Op("in", JsonValue.Create(t.Tag), Var($"frontmatter.{NoteKeys.Tags}")) : Any, false),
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
        if (Scalars.TryGetValue(field, out var scalar))
        {
            return values.Any(v => !IsText(v) || Sentinels.Contains(v))
                ? (Any, false)
                : (AnyOf(values.Select(v => field == WorkItemFields.Title.Name ? Op("or", StrictEquals(scalar.Path, v), PathEquals(v)) : StrictEquals(scalar.Path, v))), scalar.Exact);
        }

        if (field == WorkItemFields.Id.Name)
        {
            return (AnyOf(values.Select(PathEquals)), true);
        }

        return field == WorkItemFields.Parent.Name ? (AnyOf(values.Select(v => Links(NoteKeys.Parent, v))), false) : (Any, false);
    }

    // Anything else YAML may resolve to a number, boolean, null or date, which never equals the mapper's text.
    private static bool IsText(string value) =>
        value.Length > 0 && !char.IsWhiteSpace(value[0]) && !char.IsWhiteSpace(value[^1])
        && value[0] is not ('-' or '+' or '.' or '~' or (>= '0' and <= '9')) && !Keywords.Contains(value);

    private static JsonNode Relation(RelationTo relation) =>
        relation.Kind == RelationKind.References || !PlainKey().IsMatch(relation.Kind.Value) ? Any : Links(relation.Kind.Value, relation.Target.Value);

    // A link or list of links; substring so "[[id|alias]]" variants over-match rather than miss.
    private static JsonNode Links(string key, string target)
    {
        var path = $"frontmatter.{key}";
        return Op(
            "or",
            Op("in", JsonValue.Create(target), Var(path)),
            Op("some", Var(path), Op("in", JsonValue.Create(target), Var(""))));
    }

    private JsonNode PathEquals(string id) =>
        Op("===", Var("path"), JsonValue.Create(Wikilink.TryId(id) is { } parsed ? NotePaths.PathOf(parsed, notesFolder) : id));

    private static JsonNode StrictEquals(string path, string value) => Op("===", Var(path), JsonValue.Create(value));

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
