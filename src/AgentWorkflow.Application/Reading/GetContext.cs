using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Reading;

// A stage reads only its projection plus the parent sections it declares, never the whole note.
public sealed class GetContext(IWorkItemReader reader, IWorkflowRuntime workflow)
{
    public async Task<Outcome<ContextView>> RunAsync(string? id, string? stage, string? section, bool parent, CancellationToken ct)
    {
        var parsed = WorkItemId.Create(id);
        var stateName = StateName.Create(stage);
        if (parsed is not Outcome<WorkItemId>.Ok { Value: var itemId } || stateName is not Outcome<StateName>.Ok { Value: var state })
        {
            return Outcome.Fail<ContextView>([.. Failures(parsed), .. Failures(stateName)]);
        }

        if (await reader.GetAsync(itemId, ct) is not { Value: var item })
        {
            return Outcome.Fail<ContextView>(Reads.NotFound(itemId.Value));
        }

        var typeOf = workflow.Definition.TypeOf(item.Type);
        if (typeOf is not Outcome<ItemTypeDefinition>.Ok { Value: var type })
        {
            return Outcome.Fail<ContextView>(((Outcome<ItemTypeDefinition>.Failed)typeOf).Violations);
        }

        if ((type.ClaimAt(state) ?? type.ClaimInto(state)) is not { Context: var context })
        {
            return Outcome.Fail<ContextView>(new Violation(
                ViolationCode.NotFound, $"'{state}' is not a stage of type '{type.Name}'.", state.Value));
        }

        if (section is not null)
        {
            return await FetchAsync(item, type.Name.Value, state, context, section, parent, ct);
        }

        var own = await SectionsAsync(itemId, context?.Sections ?? [], ct) ?? new Dictionary<string, string>();
        var parentView = item.Parent is { } parentId && context?.Parent.Count > 0
            && await SectionsAsync(parentId, context.Parent, ct) is { } parentSections
                ? new ParentContextView(parentId.Value, [.. parentSections.Select(p => new SectionIndexEntry(p.Key, p.Value.Length))])
                : null;
        return Outcome.Ok(new ContextView(item.Id.Value, type.Name.Value, state.Value, own, parentView, Feedback(item), LastReview: LastReview(item, type)));
    }

    // Exact match against the stage's declared parent sections: nothing undeclared, absent or blank is ever returned.
    private async Task<Outcome<ContextView>> FetchAsync(
        WorkItem item, string type, StateName state, ContextSpec? context, string? section, bool parent, CancellationToken ct)
    {
        var declared = context?.Parent.FirstOrDefault(n => string.Equals(n.Value, section, StringComparison.Ordinal));
        if (!parent || declared is null || item.Parent is not { } parentId
            || await reader.GetSectionsAsync(parentId, [declared], ct) is not { Value: var sections }
            || !sections.TryGetValue(declared, out var text))
        {
            return Outcome.Fail<ContextView>(new Violation(
                ViolationCode.SectionNotReadable,
                parent
                    ? $"Section '{section}' is not a parent section this stage declares and the parent has."
                    : "Fetching a section needs parent=true; only parent sections are fetchable.",
                section));
        }

        return Outcome.Ok(new ContextView(
            item.Id.Value, type, state.Value, new Dictionary<string, string>(), null, [], new SectionView(declared.Value, text)));
    }

    private static IReadOnlyList<FeedbackView> Feedback(WorkItem item) =>
        [.. item.Activities.Where(a => !a.IsResolved && a.Findings.Count > 0).Select(View)];

    // Resolved or not, so a re-reviewer still sees the blockers after the producer resubmitted. Only the type's own
    // review activity kinds count: a later build note must not displace the review.
    private static FeedbackView? LastReview(WorkItem item, ItemTypeDefinition type)
    {
        var kinds = type.Transitions.Select(t => t.Review?.ActivityKind).OfType<ActivityKind>().ToHashSet();
        return item.Activities.LastOrDefault(a => kinds.Contains(a.Kind) && (a.Findings.Count > 0 || a.Note is not null)) is { } last
            ? View(last)
            : null;
    }

    private static FeedbackView View(Activity a) => new(
        a.Kind.Value, a.Outcome.Value, a.Actor.Value, a.At, a.Note, [.. a.Findings.Select(f => new FindingView(f.Title, f.Text))]);

    // Projection order, so the reader sees sections as the definition lists them.
    private async Task<IReadOnlyDictionary<string, string>?> SectionsAsync(
        WorkItemId id, IReadOnlyList<SectionName> projection, CancellationToken ct)
    {
        if (projection.Count == 0)
        {
            return null;
        }

        if (await reader.GetSectionsAsync(id, projection, ct) is not { Value: var sections })
        {
            return null;
        }

        var ordered = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in projection.Where(sections.ContainsKey).Distinct())
        {
            ordered[name.Value] = sections[name];
        }

        return ordered;
    }

    private static IEnumerable<Violation> Failures<T>(Outcome<T> outcome) =>
        outcome is Outcome<T>.Failed failed ? failed.Violations : [];
}
