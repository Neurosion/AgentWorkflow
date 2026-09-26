using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.WorkItems;

// Targeted edits a writer applies in place. Only Created carries the whole note, because it doesn't exist yet.
public abstract record WorkItemChange
{
    private WorkItemChange() { }

    public sealed record Created(
        ItemTypeName Type,
        string Title,
        StateName State,
        WorkItemId? Parent,
        Origin? Origin,
        FileScope Scope,
        IReadOnlyList<Relation> Relations,
        IReadOnlyList<KeyValuePair<SectionName, string>> Sections) : WorkItemChange
    {
        public IReadOnlyList<Relation> Relations { get; init => field = ValueList<Relation>.From(value); } = ValueList<Relation>.From(Relations);

        public IReadOnlyList<KeyValuePair<SectionName, string>> Sections { get; init => field = ValueList<KeyValuePair<SectionName, string>>.From(value); } =
            ValueList<KeyValuePair<SectionName, string>>.From(Sections);
    }

    public sealed record LeaseSet(Lease? Lease) : WorkItemChange;

    public sealed record StateSet(StateName State) : WorkItemChange;

    public sealed record AssigneeSet(RoleName? Assignee) : WorkItemChange;

    public sealed record PrioritySet(int? Priority) : WorkItemChange;

    public sealed record TitleSet(string Title) : WorkItemChange;

    public sealed record ScopeSet(FileScope Scope) : WorkItemChange;

    public sealed record TransitionAppended(TransitionRecord Transition) : WorkItemChange;

    public sealed record ActivityAppended(Activity Activity) : WorkItemChange;

    public sealed record ActivityResolved(int Index, Activity Activity) : WorkItemChange;

    public sealed record SectionReplaced(SectionName Section, string Content) : WorkItemChange;

    public sealed record RelationsReplaced(RelationKind Kind, IReadOnlyList<WorkItemId> Targets) : WorkItemChange
    {
        public IReadOnlyList<WorkItemId> Targets { get; init => field = ValueList<WorkItemId>.From(value); } = ValueList<WorkItemId>.From(Targets);
    }

    // Whole list: the store can't update one list element in place.
    public sealed record DecisionsReplaced(IReadOnlyList<Decision> Decisions) : WorkItemChange
    {
        public IReadOnlyList<Decision> Decisions { get; init => field = ValueList<Decision>.From(value); } = ValueList<Decision>.From(Decisions);
    }
}
