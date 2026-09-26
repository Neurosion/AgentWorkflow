using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Type lookup and the expanded parent→child pairs, shared by load checks and the loaded definition.
internal sealed class DefinitionScope
{
    private readonly Dictionary<ItemTypeName, ItemTypeDefinition> _types;
    private readonly HashSet<ChildRule> _allowed;

    public DefinitionScope(IReadOnlyList<ItemTypeDefinition> types, IEnumerable<ChildRule> children)
    {
        Types = types;
        _types = types.DistinctBy(t => t.Name).ToDictionary(t => t.Name);
        ChildRules = ChildRule.Expand(children, _types.Keys);
        _allowed = [.. ChildRules];
    }

    public IReadOnlyList<ItemTypeDefinition> Types { get; }

    public IReadOnlyList<ChildRule> ChildRules { get; }

    public ItemTypeDefinition? Find(ItemTypeName? name) => name is null ? null : _types.GetValueOrDefault(name);

    public bool IsAllowed(ItemTypeName parent, ItemTypeName child) => _allowed.Contains(new(parent, child));

    public bool CanBeChild(ItemTypeName type) => _allowed.Any(r => r.Child == type);

    public IEnumerable<ItemTypeDefinition> ParentsOf(ItemTypeName child) =>
        ChildRules.Where(r => r.Child == child).Select(r => Find(r.Parent)).OfType<ItemTypeDefinition>();

    public IEnumerable<Violation> Declared(ItemTypeName type, string what) =>
        Find(type) is null ? [Invalid.Type(type, what)] : [];

    // Undeclared types are reported by Declared; only a disallowed pair of declared types is reported here.
    public IEnumerable<Violation> Allowed(ItemTypeName parent, ItemTypeName child, string what) =>
        Find(parent) is not null && Find(child) is not null && !IsAllowed(parent, child)
            ? [Invalid.Child(parent, child, what)]
            : [];
}
