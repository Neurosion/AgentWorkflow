using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Domain.Policy;

// Ids of the entries a submit creates, by key, once they are allocated.
public sealed record KeyMap(IReadOnlyDictionary<string, WorkItemId> Ids)
{
    public WorkItemId Of(string key) =>
        Ids.TryGetValue(key, out var id) ? id : throw new KeyNotFoundException($"No id for key '{key}'.");

    public WorkItemId Resolve(WorkItemId id) => EntryKeys.IsPlaceholder(id) ? Of(id.Value[1..]) : id;
}

// A planned child without an id: ids are reserved on the parent only after the whole plan validates.
// Parent and relation targets may be placeholders (EntryKeys) until Resolve.
public sealed record ChildDraft
{
    public ChildDraft(
        ItemTypeName type,
        string title,
        StateName state,
        WorkItemId parent,
        Origin origin,
        FileScope scope,
        IEnumerable<Relation> relations,
        IEnumerable<KeyValuePair<SectionName, string>> sections,
        string? key = null)
    {
        Type = type ?? throw new ArgumentNullException(nameof(type));
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        Title = title;
        State = state ?? throw new ArgumentNullException(nameof(state));
        Parent = parent ?? throw new ArgumentNullException(nameof(parent));
        Origin = origin ?? throw new ArgumentNullException(nameof(origin));
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        Relations = ValueList<Relation>.From(relations);
        Sections = ValueList<KeyValuePair<SectionName, string>>.From(sections);
        Key = key;
    }

    // Submit-local; never stored.
    public string? Key { get; }

    public ItemTypeName Type { get; }

    public string Title { get; }

    public StateName State { get; }

    public WorkItemId Parent { get; }

    public Origin Origin { get; }

    public FileScope Scope { get; }

    public IReadOnlyList<Relation> Relations { get; }

    public IReadOnlyList<KeyValuePair<SectionName, string>> Sections { get; }

    // Placeholders become allocated ids and {@key} markers in text expand to them.
    public ChildDraft Resolve(KeyMap map)
    {
        ArgumentNullException.ThrowIfNull(map);
        return new(
            Type,
            TextMarkers.Expand(Title, k => map.Of(k)),
            State,
            map.Resolve(Parent),
            Origin,
            Scope,
            Relations.Select(r => r with { Target = map.Resolve(r.Target) }),
            Sections.Select(s => new KeyValuePair<SectionName, string>(s.Key, TextMarkers.Expand(s.Value, k => map.Of(k)))),
            Key);
    }

    public Outcome<WorkItem> Materialize(WorkItemId id) =>
        WorkItem.Create(
            id, Type, Title, State, Parent, Origin, Scope,
            Relations,
            Sections);
}
