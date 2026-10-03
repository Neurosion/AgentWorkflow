using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application;

// Role → tools, derived from the definition so a role never sees a tool it can't legally use.
public static class RoleTools
{
    private static readonly TriggerName[] DedicatedTriggers = [WorkflowTriggers.Ask, WorkflowTriggers.Answer];

    // Every role the definition names; rollup is the server's own and never a session.
    public static IReadOnlySet<RoleName> Roles(WorkflowDefinition def)
    {
        ArgumentNullException.ThrowIfNull(def);
        return def.Types
            .SelectMany(t => t.Stages.Select(s => s.Role).Concat(t.Transitions.SelectMany(tr => tr.Roles)))
            .Where(r => r != WorkflowRoles.System)
            .ToHashSet();
    }

    // Answer roles are humans: they answer parked items and assign work rather than raise flags or ask.
    // Read tools go to every role: answering a decision needs the item.
    public static IReadOnlySet<string> For(WorkflowDefinition def, RoleName role)
    {
        ArgumentNullException.ThrowIfNull(def);
        ArgumentNullException.ThrowIfNull(role);
        if (!Roles(def).Contains(role))
        {
            return new HashSet<string>();
        }

        var owned = def.Types.Where(t => t.Stages.Any(s => s.Role == role)).ToList();
        var transitions = def.Types.SelectMany(t => t.Transitions).Where(t => t.Roles.Contains(role)).ToList();
        var answers = transitions.Any(t => t.Trigger == WorkflowTriggers.Answer);
        var tools = new HashSet<string>(ToolNames.Read, StringComparer.Ordinal);
        Add(tools, !answers, ToolNames.RaiseFlag, ToolNames.AskDecision);
        Add(tools, answers, ToolNames.AnswerDecision, ToolNames.Assign);
        Add(tools, owned.Count > 0, ToolNames.ClaimNext);
        Add(tools, transitions.Any(t => !DedicatedTriggers.Contains(t.Trigger)), ToolNames.Submit);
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
