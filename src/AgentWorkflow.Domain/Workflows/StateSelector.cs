using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Resolved against each child's own type at evaluation; prefer Class, States only for class-less states.
public abstract record StateSelector
{
    private StateSelector() { }

    public abstract IReadOnlySet<StateName> Resolve(ItemTypeDefinition type);

    public sealed record States : StateSelector
    {
        public States(IEnumerable<StateName> names) => Names = ValueList<StateName>.From(names);

        public IReadOnlyList<StateName> Names { get; }

        public override IReadOnlySet<StateName> Resolve(ItemTypeDefinition type) =>
            Names.Where(type.IsDeclared).ToHashSet();
    }

    public sealed record Class(StateClass Of) : StateSelector
    {
        public override IReadOnlySet<StateName> Resolve(ItemTypeDefinition type) =>
            type.States.Where(Of.Includes).Select(s => s.Name).ToHashSet();
    }
}
