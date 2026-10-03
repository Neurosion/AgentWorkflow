using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// Holds while the item's parent is in one of the listed states; a parentless item fails.
public sealed class ParentInGuard(IReadOnlyList<StateName> states) : IGuard
{
    public const string GuardName = "parent-in";

    public string Name => GuardName;

    public IReadOnlyList<Violation> Check(GuardContext context)
    {
        var ctx = context.Context;
        var parentId = ctx.Item.Parent?.Value ?? ctx.Item.Id.Value;
        var listed = string.Join(", ", states);
        return ctx.Parent is not { } parent
            ? [new(ViolationCode.NotReady, $"State '{ctx.Item.State}' needs a parent in [{listed}]; parent '{parentId}' is missing.", parentId)]
            : states.Contains(parent.State)
                ? []
                : [new(ViolationCode.NotReady, $"Parent '{parent.Id}' is in '{parent.State}', not in [{listed}].", parent.Id.Value)];
    }
}
