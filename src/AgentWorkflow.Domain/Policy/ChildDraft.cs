using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Domain.Policy;

// A planned child without an id: ids are reserved on the parent only after the whole plan validates.
public sealed record ChildDraft
{
    public ChildDraft(
        ItemTypeName type,
        string title,
        StateName state,
        WorkItemId parent,
        Origin origin,
        FileScope scope,
        IEnumerable<WorkItemId> dependsOn,
        IEnumerable<KeyValuePair<SectionName, string>> sections)
    {
        Type = type ?? throw new ArgumentNullException(nameof(type));
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        Title = title;
        State = state ?? throw new ArgumentNullException(nameof(state));
        Parent = parent ?? throw new ArgumentNullException(nameof(parent));
        Origin = origin ?? throw new ArgumentNullException(nameof(origin));
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        DependsOn = ValueList<WorkItemId>.From(dependsOn);
        Sections = ValueList<KeyValuePair<SectionName, string>>.From(sections);
    }

    public ItemTypeName Type { get; }

    public string Title { get; }

    public StateName State { get; }

    public WorkItemId Parent { get; }

    public Origin Origin { get; }

    public FileScope Scope { get; }

    public IReadOnlyList<WorkItemId> DependsOn { get; }

    public IReadOnlyList<KeyValuePair<SectionName, string>> Sections { get; }

    public Outcome<WorkItem> Materialize(WorkItemId id) =>
        WorkItem.Create(
            id, Type, Title, State, Parent, Origin, Scope,
            DependsOn.Select(d => new Relation(RelationKind.DependsOn, d)),
            Sections);
}
