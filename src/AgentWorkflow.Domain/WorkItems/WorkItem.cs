using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using static AgentWorkflow.Domain.WorkItems.WorkItemChange;

namespace AgentWorkflow.Domain.WorkItems;

// Commands trust the caller's policy check (role, lease, legality); they only keep the item consistent
// and record what changed. Derived states are computed by policy, never stored here.
public sealed class WorkItem
{
    private readonly List<Relation> _relations;
    private readonly Dictionary<SectionName, string> _sections;
    private readonly List<Activity> _activities;
    private readonly List<TransitionRecord> _transitions;
    private readonly List<WorkItemChange> _changes = [];
    private readonly Dictionary<string, FieldValue> _fields;

    public WorkItem(
        WorkItemId id,
        ItemTypeName type,
        string title,
        StateName state,
        WorkItemId? parent = null,
        Origin? origin = null,
        FileScope? scope = null,
        Lease? lease = null,
        string? malformedLease = null,
        IEnumerable<string>? tags = null,
        IEnumerable<Relation>? relations = null,
        IEnumerable<KeyValuePair<SectionName, string>>? sections = null,
        IEnumerable<Activity>? activities = null,
        IEnumerable<TransitionRecord>? transitions = null,
        int? priority = null,
        RoleName? assignee = null,
        IEnumerable<KeyValuePair<string, FieldValue>>? fields = null)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Type = type ?? throw new ArgumentNullException(nameof(type));
        Title = Require.NonBlank(title, nameof(title));
        State = state ?? throw new ArgumentNullException(nameof(state));
        Parent = parent;
        Origin = origin;
        Scope = scope ?? FileScope.Empty;
        Lease = lease;
        MalformedLease = malformedLease;
        Priority = priority;
        Assignee = assignee;
        Tags = ValueList<string>.From(tags ?? []);
        _relations = [.. relations ?? []];
        _sections = new(sections ?? []);
        _activities = [.. activities ?? []];
        _transitions = [.. transitions ?? []];
        _fields = new(fields ?? [], StringComparer.Ordinal);
    }

    public WorkItemId Id { get; }

    // Type and Parent are fixed at creation: moving an item would orphan its children's history.
    public ItemTypeName Type { get; }

    public WorkItemId? Parent { get; }

    public Origin? Origin { get; }

    public string Title { get; private set; }

    public StateName State { get; private set; }

    public FileScope Scope { get; private set; }

    public Lease? Lease { get; private set; }

    // Raw store value when the lease shape is unreadable; Lease is then null (claimable).
    public string? MalformedLease { get; private set; }

    // Lower claims first; unset sorts last. Set in the store or by an effect, never by an agent's output.
    public int? Priority { get; private set; }

    // The role meant to pick the item up; null = any role owning its stage.
    public RoleName? Assignee { get; private set; }

    public IReadOnlyList<string> Tags { get; }

    // Workflow-declared fields that hold a value; an unset field is absent.
    public IReadOnlyDictionary<string, FieldValue> Fields => _fields.AsReadOnly();

    public IReadOnlyList<Relation> Relations => _relations.AsReadOnly();

    public IReadOnlyDictionary<SectionName, string> Sections => _sections.AsReadOnly();

    public IReadOnlyList<Activity> Activities => _activities.AsReadOnly();

    public IReadOnlyList<TransitionRecord> Transitions => _transitions.AsReadOnly();

    public IReadOnlyList<WorkItemChange> PendingChanges => _changes.AsReadOnly();

    public static Outcome<WorkItem> Create(
        WorkItemId id,
        ItemTypeName type,
        string title,
        StateName initial,
        WorkItemId? parent,
        Origin? origin,
        FileScope scope,
        IEnumerable<Relation> relations,
        IEnumerable<KeyValuePair<SectionName, string>> sections)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var distinct = relations.Distinct().ToList();
        var rejected = distinct.Select(r => r.Kind).Distinct().Select(UnsettableKind).OfType<Violation>().ToList();
        if (rejected.Count > 0)
        {
            return Outcome.Fail<WorkItem>(rejected);
        }

        var sectionList = sections.ToList();
        var item = new WorkItem(id, type, title, initial, parent, origin, scope, relations: distinct, sections: sectionList);
        item._changes.Add(new Created(type, item.Title, initial, parent, origin, scope, item._relations, sectionList));
        return Outcome.Ok(item);
    }

    public void Claim(Lease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        Lease = lease;
        MalformedLease = null;
        _changes.Add(new LeaseSet(lease));
    }

    public Outcome<Lease> Release()
    {
        if (Lease is not { } released)
        {
            return Outcome.Fail<Lease>(new Violation(ViolationCode.NotFound, "No lease to release.", Id.Value));
        }

        Lease = null;
        _changes.Add(new LeaseSet(null));
        return Outcome.Ok(released);
    }

    public Outcome<string> Retitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return Outcome.Fail<string>(new Violation(ViolationCode.Rejected, "Title must not be blank.", Id.Value));
        }

        Title = title;
        _changes.Add(new TitleSet(title));
        return Outcome.Ok(title);
    }

    public void Assign(RoleName? assignee)
    {
        Assignee = assignee;
        _changes.Add(new AssigneeSet(assignee));
    }

    public void SetPriority(int? priority)
    {
        Priority = priority;
        _changes.Add(new PrioritySet(priority));
    }

    public void SetField(string name, FieldValue? value)
    {
        Require.NonBlank(name, nameof(name));
        if (value is null)
        {
            _fields.Remove(name);
        }
        else
        {
            _fields[name] = value;
        }

        _changes.Add(new FieldSet(name, value));
    }

    public void SetScope(FileScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        Scope = scope;
        _changes.Add(new ScopeSet(scope));
    }

    public TransitionRecord ApplyTransition(
        StateName to, RoleName role, ActorId actor, DateTimeOffset now, OperationId? op = null, WorkItemId? cause = null,
        bool keepAssignee = false)
    {
        var record = new TransitionRecord(State, to, role, actor, now, op, cause);
        AppendTransition(record);
        State = to;
        _changes.Add(new StateSet(to));
        if (!keepAssignee && Assignee is not null)
        {
            Assign(null);
        }

        return record;
    }

    public Outcome<Activity> AppendActivity(
        ActivityKind kind,
        ActivityOutcome outcome,
        string? note,
        ActorId actor,
        DateTimeOffset now,
        IEnumerable<FindingRecord>? findings = null,
        ActivityRef? @ref = null)
    {
        var activity = new Activity(kind, outcome, note, actor, now, Findings: [.. findings ?? []], Ref: @ref);
        _activities.Add(activity);
        _changes.Add(new ActivityAppended(activity));
        return Outcome.Ok(activity);
    }

    // Activities have no id; the append-only list makes the position stable.
    public Outcome<Activity> ResolveActivity(int index, DateTimeOffset now)
    {
        if (index < 0 || index >= _activities.Count)
        {
            return Outcome.Fail<Activity>(new Violation(ViolationCode.NotFound, $"Activity {index} not found.", index.ToString()));
        }

        if (_activities[index].IsResolved)
        {
            return Outcome.Fail<Activity>(new Violation(ViolationCode.Rejected, $"Activity {index} is already resolved.", index.ToString()));
        }

        var resolved = _activities[index] with { ResolvedAt = now };
        _activities[index] = resolved;
        _changes.Add(new ActivityResolved(index, resolved));
        return Outcome.Ok(resolved);
    }

    public void ReplaceSection(SectionName section, string content)
    {
        ArgumentNullException.ThrowIfNull(section);
        ArgumentNullException.ThrowIfNull(content);
        _sections[section] = content;
        _changes.Add(new SectionReplaced(section, content));
    }

    public Outcome<IReadOnlyList<Relation>> SetRelations(RelationKind kind, IEnumerable<WorkItemId> targets)
    {
        if (UnsettableKind(kind) is { } rejected)
        {
            return Outcome.Fail<IReadOnlyList<Relation>>(rejected);
        }

        var distinct = targets.Distinct().ToList();
        if (distinct.FirstOrDefault(EntryKeys.IsPlaceholder) is { } unresolved)
        {
            return Outcome.Fail<IReadOnlyList<Relation>>(new Violation(ViolationCode.Rejected, $"Relation target '{unresolved}' is an unresolved key reference.", kind.Value));
        }

        var replaced = distinct.Select(t => new Relation(kind, t)).ToList();
        _relations.RemoveAll(r => r.Kind == kind);
        _relations.AddRange(replaced);
        _changes.Add(new RelationsReplaced(kind, distinct));
        return Outcome.Ok<IReadOnlyList<Relation>>(replaced.AsReadOnly());
    }

    private void AppendTransition(TransitionRecord record)
    {
        _transitions.Add(record);
        _changes.Add(new TransitionAppended(record));
    }

    private static Violation? UnsettableKind(RelationKind kind)
    {
        if (kind == RelationKind.References)
        {
            return new(ViolationCode.Rejected, "'references' is derived from prose and can't be set.", kind.Value);
        }

        return kind.IsHierarchy
            ? new(ViolationCode.Rejected, $"'{kind}' is the item hierarchy, fixed at creation.", kind.Value)
            : null;
    }
}
