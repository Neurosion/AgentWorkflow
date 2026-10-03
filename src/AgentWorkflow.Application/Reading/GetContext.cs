using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Reading;

// A stage reads only its projection plus the parent sections it declares, never the whole note.
public sealed class GetContext(IWorkItemReader reader, IWorkflowRuntime workflow)
{
    public async Task<Outcome<ContextView>> RunAsync(string? id, string? stage, CancellationToken ct)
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

        var own = await SectionsAsync(itemId, context?.Sections ?? [], ct) ?? new Dictionary<string, string>();
        var parent = item.Parent is { } parentId && context?.Parent.Count > 0
            && await SectionsAsync(parentId, context.Parent, ct) is { } parentSections
                ? new ParentContextView(parentId.Value, parentSections)
                : null;
        return Outcome.Ok(new ContextView(item.Id.Value, type.Name.Value, state.Value, own, parent, Feedback(item)));
    }

    private static IReadOnlyList<FeedbackView> Feedback(WorkItem item) =>
    [
        .. item.Activities.Where(a => !a.IsResolved && a.Findings.Count > 0).Select(a => new FeedbackView(
            a.Kind.Value, a.Outcome.Value, a.Actor.Value, a.At, a.Note, [.. a.Findings.Select(f => new FindingView(f.Title, f.Text))])),
    ];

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
