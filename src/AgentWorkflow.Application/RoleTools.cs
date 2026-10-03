using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application;

// Role → tools, derived from the definition so a role never sees a tool it can't legally use.
public static class RoleTools
{
    // Every role the definition names; rollup is the server's own and never a session.
    public static IReadOnlySet<RoleName> Roles(WorkflowDefinition def)
    {
        ArgumentNullException.ThrowIfNull(def);
        return def.Types
            .SelectMany(t => t.Transitions.SelectMany(tr => tr.Roles))
            .Where(r => r != WorkflowRoles.System)
            .ToHashSet();
    }

    // Answer roles are humans: they answer asks through submit and assign work rather than raise flags.
    // Read tools go to every role: answering a decision needs the item.
    public static IReadOnlySet<string> For(WorkflowDefinition def, RoleName role)
    {
        ArgumentNullException.ThrowIfNull(def);
        ArgumentNullException.ThrowIfNull(role);
        if (!Roles(def).Contains(role))
        {
            return new HashSet<string>();
        }

        var owned = def.Types.Where(t => t.Claims.Any(c => c.Roles.Contains(role))).ToList();
        var transitions = def.Types.SelectMany(t => t.Transitions).Where(t => t.Roles.Contains(role)).ToList();
        var answers = transitions.Any(t => t.Trigger == WorkflowTriggers.Answer);
        var tools = new HashSet<string>(ToolNames.Read, StringComparer.Ordinal);
        Add(tools, !answers, ToolNames.RaiseFlag);
        Add(tools, answers, ToolNames.Assign);
        Add(tools, owned.Count > 0, ToolNames.ClaimNext);
        Add(tools, transitions.Count > 0, ToolNames.Submit);
        Add(tools, owned.Any(t => t.HasFileScope), ToolNames.CheckFileScope, ToolNames.OpenWorktree);
        return tools;
    }

    private static void Add(HashSet<string> tools, bool when, params string[] names)
    {
        if (when)
        {
            tools.UnionWith(names);
        }
    }
}
