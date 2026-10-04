using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Scoping;

namespace AgentWorkflow.Domain.Policy;

// Routes by the item's declared file scope against a named path set of the definition. Each scope glob is matched as a
// literal path, so patterns should name extensions as well as folders. An empty scope is never inside, so it takes the full route.
public sealed class PathSetGuard(IGlobMatcher matcher, string set, bool within) : IGuard
{
    public const string WithinName = "scope-within";
    public const string OutsideName = "scope-outside";

    public string Name => within ? WithinName : OutsideName;

    public string Set => set;

    public bool Within => within;

    public bool ReadsOutput => false;

    public IReadOnlyList<Violation> Check(GuardContext context)
    {
        var scope = context.Item.Scope;
        var inside = context.Definition.PathSets.TryGetValue(set, out var patterns)
            && !scope.IsEmpty
            && scope.Globs.All(glob => RepoPath.Normalize(glob) is Outcome<string>.Ok { Value: var path } && matcher.IsMatch(patterns, path));
        return inside == within
            ? []
            : [new(ViolationCode.GuardFailed,
                within
                    ? $"Item '{context.Item.Id}' scope [{string.Join(", ", scope.Globs)}] is not entirely within path set '{set}'."
                    : $"Item '{context.Item.Id}' scope [{string.Join(", ", scope.Globs)}] is entirely within path set '{set}'.",
                context.Item.Id.Value)];
    }
}
