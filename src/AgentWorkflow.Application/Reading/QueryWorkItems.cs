using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Application.Reading;

// All predicates are ANDed. Keys: field name → value, tag, relation kind → target id, section → pattern.
public sealed record WorkItemFilter(
    IReadOnlyDictionary<string, string>? Fields = null,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyDictionary<string, string>? Relations = null,
    IReadOnlyDictionary<string, string>? Sections = null);

public sealed class QueryWorkItems(IWorkItemReader reader)
{
    public async Task<Outcome<IReadOnlyList<WorkItemSummary>>> RunAsync(WorkItemFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var built = Outcome.Combine(Predicates(filter));
        if (built is Outcome<IReadOnlyList<ISpecification<WorkItem>>>.Failed invalid)
        {
            return Outcome.Fail<IReadOnlyList<WorkItemSummary>>(invalid.Violations);
        }

        var predicates = ((Outcome<IReadOnlyList<ISpecification<WorkItem>>>.Ok)built).Value;
        if (predicates.Count == 0)
        {
            return Outcome.Fail<IReadOnlyList<WorkItemSummary>>(
                new Violation(ViolationCode.Rejected, "A query needs at least one predicate.", "filter"));
        }

        // An unsupported target fails the whole query: an empty or partial answer would read as "none match".
        var spec = predicates.Count == 1 ? predicates[0] : new And<WorkItem>(predicates);
        if (reader.Capabilities.Check(spec) is { Count: > 0 } unsupported)
        {
            return Outcome.Fail<IReadOnlyList<WorkItemSummary>>(unsupported);
        }

        var items = new List<WorkItemSummary>();
        await foreach (var read in reader.QueryAsync(spec, ct))
        {
            items.Add(WorkItemSummary.Of(read.Value));
        }

        return Outcome.Ok<IReadOnlyList<WorkItemSummary>>(items);
    }

    private static IEnumerable<Outcome<ISpecification<WorkItem>>> Predicates(WorkItemFilter filter) =>
    [
        .. (filter.Fields ?? new Dictionary<string, string>()).Select(f => FieldPredicate(f.Key, f.Value)),
        .. (filter.Tags ?? []).Select(TagPredicate),
        .. (filter.Relations ?? new Dictionary<string, string>()).Select(r => RelationPredicate(r.Key, r.Value)),
        .. (filter.Sections ?? new Dictionary<string, string>()).Select(s => SectionPredicate(s.Key, s.Value)),
    ];

    // An undeclared field still becomes a term, so the store's capability check names it (field:x).
    private static Outcome<ISpecification<WorkItem>> FieldPredicate(string name, string? value) =>
        string.IsNullOrWhiteSpace(name) || value is null
            ? Reject("Field predicates need a name and a value.", name)
            : Outcome.Ok<ISpecification<WorkItem>>(new FieldEquals<WorkItem>(
                WorkItemFields.All.FirstOrDefault(f => f.Name == name) ?? new Field<WorkItem>(name, _ => []), value));

    private static Outcome<ISpecification<WorkItem>> TagPredicate(string? tag) =>
        string.IsNullOrWhiteSpace(tag)
            ? Reject("Tags must not be blank.", "tags")
            : Outcome.Ok<ISpecification<WorkItem>>(new TagContains(tag));

    private static Outcome<ISpecification<WorkItem>> RelationPredicate(string kind, string? target) =>
        (RelationKind.Create(kind), WorkItemId.Create(target)) is (Outcome<RelationKind>.Ok k, Outcome<WorkItemId>.Ok t)
            ? Outcome.Ok<ISpecification<WorkItem>>(new RelationTo(k.Value, t.Value))
            : Reject("Relation predicates need a kind and a target id.", kind);

    private static Outcome<ISpecification<WorkItem>> SectionPredicate(string section, string? pattern) =>
        SectionName.Create(section) is not Outcome<SectionName>.Ok { Value: var name }
            ? Reject("Section predicates need a section name.", section)
            : SectionMatches.Create(name, pattern) switch
            {
                Outcome<SectionMatches>.Ok ok => Outcome.Ok<ISpecification<WorkItem>>(ok.Value),
                Outcome<SectionMatches>.Failed failed => Outcome.Fail<ISpecification<WorkItem>>(failed.Violations),
                _ => throw new InvalidOperationException("Unknown outcome."),
            };

    private static Outcome<ISpecification<WorkItem>> Reject(string message, string? target) =>
        Outcome.Fail<ISpecification<WorkItem>>(new Violation(ViolationCode.Rejected, message, target));
}
