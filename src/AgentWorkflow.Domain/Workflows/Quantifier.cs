using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Closed: policy branches on it, so no Custom.
public sealed record Quantifier : NonBlankString
{
    public static readonly Quantifier AllIn = new("all-in");
    public static readonly Quantifier AnyIn = new("any-in");
    public static readonly Quantifier NoneIn = new("none-in");

    private Quantifier(string value) : base(value) { }

    // `tested`: whether each child is in the selector.
    public bool Holds(IEnumerable<bool> tested) =>
        this == AllIn ? tested.All(x => x)
        : this == AnyIn ? tested.Any(x => x)
        : !tested.Any(x => x);

    // Any-in with none in blames every child. No children, no offenders: gates bound that case with Min.
    public IEnumerable<T> Offenders<T>(IReadOnlyList<(T Child, bool In)> tested) =>
        this == AllIn ? tested.Where(t => !t.In).Select(t => t.Child)
        : this == NoneIn ? tested.Where(t => t.In).Select(t => t.Child)
        : tested.Any(t => t.In) ? [] : tested.Select(t => t.Child);
}
