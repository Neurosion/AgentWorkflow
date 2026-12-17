namespace AgentWorkflow.Core.Contracts;

// Type `derived:` rules. A read-model label, never an action: it moves nothing and writes nothing.
//   - {name: <label>, state: <state>?, when: [<condition>...]}
// A rule holds when the item is in `state` (if set) and every condition holds. The labels of the rules that hold are the item's
// derived names, in file order, each once (same name twice = either rule). The first is the display label.
// Conditions (one kind per mapping):
//   {children: <type>, all-in | any-in | none-in: <state selector>, min: N}   the `children` guard grammar, flat; min defaults 1 for all-in, else 0
//   {lease: held | free}                       held = a lease whose expiry is still ahead; free = none, or expired
//   {activity: <kind>, outcome?: <text>, unresolved?: true}   the latest activity of the kind decides
public sealed record DerivedRule(string Name, string? State, IReadOnlyList<DerivedCondition> When);

public abstract record DerivedCondition;

// States are already resolved (selector classes expanded, united across Types). Op is all-in | any-in | none-in.
public sealed record DerivedChildren(IReadOnlyList<string> Types, string Op, IReadOnlyList<string> States, int Min) : DerivedCondition;

public sealed record DerivedLease(bool Held) : DerivedCondition;

public sealed record DerivedActivity(string Kind, string? Outcome, bool UnresolvedOnly) : DerivedCondition;
