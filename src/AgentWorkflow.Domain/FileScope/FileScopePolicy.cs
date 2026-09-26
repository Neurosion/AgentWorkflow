using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Scoping;

// Fail closed: anything short of an own live lease on a scoped item with a matching glob blocks.
public sealed class FileScopePolicy(IGlobMatcher matcher)
{
    public Outcome<string> Check(ItemTypeDefinition type, WorkItem item, ActorId actor, DateTimeOffset now, string? relativePath)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(actor);

        var normalized = RepoPath.Normalize(relativePath);
        if (normalized is not Outcome<string>.Ok { Value: var path })
        {
            return normalized;
        }

        if (!type.HasFileScope || item.Scope.IsEmpty)
        {
            return NoScope(item, $"Item '{item.Id}' declares no file scope.");
        }

        if (!Holds(item, actor, now))
        {
            return NoScope(item, $"'{actor}' holds no live lease on item '{item.Id}'.");
        }

        return matcher.IsMatch(item.Scope.Globs, path)
            ? Outcome.Ok(path)
            : Outcome.Fail<string>(new Violation(
                ViolationCode.OutOfScope,
                $"Path '{path}' is outside item '{item.Id}' scope: {string.Join(", ", item.Scope.Globs)}.",
                path));
    }

    public static bool Holds(WorkItem item, ActorId actor, DateTimeOffset now) =>
        item.Lease is { } lease && lease.Owner == actor && lease.IsLive(now);

    private static Outcome<string> NoScope(WorkItem item, string message) =>
        Outcome.Fail<string>(new Violation(ViolationCode.NoFileScope, message, item.Id.Value));
}
