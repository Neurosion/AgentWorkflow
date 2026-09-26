using AgentWorkflow.Application.Reading;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Enforcement.Assignment;

public sealed record AssignView(string Item, string? Assignee);

// Human direction only (F-50): one token-checked save of the assignee; state and lease untouched.
// No reconcile gate: assign is how a hand-edited unknown assignee gets repaired.
public sealed class Assign(
    IWorkItemReader reader,
    IWriter<WorkItemId, WorkItem> writer,
    IWorkflowRuntime workflow,
    IActorContext session)
{
    public async Task<Outcome<AssignView>> RunAsync(string? item, string? assignee, CancellationToken ct)
    {
        var def = workflow.Definition;
        var actor = session.Actor;
        if (!RoleTools.For(def, actor.Role).Contains(ToolNames.Assign))
        {
            return Outcome.Fail<AssignView>(new Violation(ViolationCode.RoleDenied, $"Role '{actor.Role}' may not assign.", ToolNames.Assign));
        }

        var parsed = WorkItemId.Create(item);
        if (parsed is not Outcome<WorkItemId>.Ok { Value: var id })
        {
            return Reads.Fail<AssignView>(parsed);
        }

        if (await reader.GetAsync(id, ct) is not { } read)
        {
            return Outcome.Fail<AssignView>(Reads.NotFound(id.Value));
        }

        var target = read.Value;
        var typeOf = def.TypeOf(target.Type);
        if (typeOf is not Outcome<ItemTypeDefinition>.Ok { Value: var type })
        {
            return Outcome.Fail<AssignView>(((Outcome<ItemTypeDefinition>.Failed)typeOf).Violations);
        }

        var role = string.IsNullOrWhiteSpace(assignee) ? null : new RoleName(assignee.Trim());
        if (role is not null && !type.IsAssignable(role))
        {
            return Outcome.Fail<AssignView>(new Violation(
                ViolationCode.Rejected, $"'{role}' is not a role owning a stage of type '{type.Name}'.", role.Value));
        }

        target.Assign(role);
        return await writer.SaveAsync(target, read.Token, ct) switch
        {
            Outcome<ConcurrencyToken>.Ok => Outcome.Ok(new AssignView(target.Id.Value, role?.Value)),
            Outcome<ConcurrencyToken>.Failed failed => Outcome.Fail<AssignView>(failed.Violations),
            _ => throw new InvalidOperationException("Unknown outcome."),
        };
    }
}
