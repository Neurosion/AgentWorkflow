using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Closed: rules name a class, resolved per type, so they survive state renames and additions.
public sealed record StateClass : NonBlankString
{
    public static readonly StateClass Terminal = new("terminal", s => s.Kind == StateKind.Terminal);
    public static readonly StateClass NonTerminal = new("non-terminal", s => s.Kind != StateKind.Terminal);
    public static readonly StateClass Park = new("park", s => s.Kind == StateKind.Park);
    public static readonly StateClass SatisfiesDependencies = new("satisfies-dependencies", s => s.SatisfiesDependencies);
    public static readonly StateClass SatisfiesSiblings = new("satisfies-siblings", s => s.SatisfiesSiblings);

    public static IReadOnlyList<StateClass> All { get; } = [Terminal, NonTerminal, Park, SatisfiesDependencies, SatisfiesSiblings];

    private readonly Func<StateDefinition, bool> _includes;

    private StateClass(string value, Func<StateDefinition, bool> includes) : base(value) => _includes = includes;

    public bool Includes(StateDefinition state) => _includes(state);
}
