using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Application.Reading;

public sealed class GetRoles(IWorkflowRuntime workflow)
{
    public Task<Outcome<RolesView>> RunAsync(CancellationToken ct)
    {
        var def = workflow.Definition;
        var roles = RoleTools.Roles(def);

        return Task.FromResult(Outcome.Ok<RolesView>(new (roles)));
    }
}
