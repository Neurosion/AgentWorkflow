using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Application.Reading;

// Read-only mirror of ToolAccess's own gate: same RoleTools.For source, so
// persona allowlists generated from this can never drift from server enforcement.
public sealed class GetRoleTools(IWorkflowRuntime workflow)
{
    public Task<Outcome<RoleToolsView>> RunAsync(string? role, CancellationToken ct)
    {
        var def = workflow.Definition;
        if (string.IsNullOrWhiteSpace(role))
        {
            var all = RoleTools.Roles(def)
                .Select(r => new RoleToolsEntry(r.Value, [.. RoleTools.For(def, r).Order()]))
                .OrderBy(e => e.Role, StringComparer.Ordinal)
                .ToArray();
            return Task.FromResult(Outcome.Ok(new RoleToolsView(all)));
        }

        var parsed = RoleName.Create(role);
        if (parsed is not Outcome<RoleName>.Ok { Value: var roleName })
        {
            return Task.FromResult(Outcome.Fail<RoleToolsView>(((Outcome<RoleName>.Failed)parsed).Violations));
        }

        if (!RoleTools.Roles(def).Contains(roleName))
        {
            return Task.FromResult(Outcome.Fail<RoleToolsView>(new Violation(
                ViolationCode.Rejected, $"'{role}' is not a role of this workflow.", role)));
        }

        var tools = RoleTools.For(def, roleName).Order().ToArray();
        return Task.FromResult(Outcome.Ok(new RoleToolsView([new RoleToolsEntry(roleName.Value, tools)])));
    }
}
