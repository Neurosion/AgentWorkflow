using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

public readonly record struct PossibilityNode(string State, string Event);

// Static event-cascade graph over action definitions. Nodes are (state, event); an edge says "firing the source node
// can enqueue the target node". Wildcards (`$var` names/states, emit-to target item) expand to every node that has an action.
public sealed class PossibilityGraph
{
    private const int MaxCycles = 1000;

    private sealed record Edge(PossibilityNode From, PossibilityNode To, string Action, bool Guarded);

    private readonly List<PossibilityNode> _nodes;
    private readonly List<Edge> _edges;

    private PossibilityGraph(List<PossibilityNode> nodes, List<Edge> edges)
    {
        _nodes = nodes;
        _edges = edges;
    }

    public static PossibilityGraph Build(IReadOnlyList<ActionDefinition> actions)
    {
        var actionNodes = actions.Select(a => new PossibilityNode(a.From, a.On.Name)).Distinct().ToList();
        var edges = actions.SelectMany(a => EdgesOf(a, actionNodes)).Distinct().ToList();
        var nodes = actionNodes.Concat(edges.SelectMany(e => new[] { e.From, e.To })).Distinct()
            .OrderBy(n => n.State, StringComparer.Ordinal).ThenBy(n => n.Event, StringComparer.Ordinal).ToList();
        return new PossibilityGraph(nodes, edges);
    }

    public IReadOnlyList<Finding> Analyze()
    {
        var findings = new List<Finding>();
        foreach (var cycle in Cycles())
        {
            var unguarded = cycle.All(step => step.Any(e => !e.Guarded));
            var path = string.Join(" -> ", cycle.Select(step => $"{Show(step[0].From)} [{step[0].Action}]").Append(Show(cycle[0][0].From)));
            findings.Add(unguarded
                ? new Finding(new Violation("unguarded-cycle", $"Cascade can loop forever: {path}"), Severity.Error)
                : new Finding(new Violation("guarded-cycle", $"Cascade can loop if guards pass: {path}"), Severity.Warning));
        }

        return findings;
    }

    // Nodes enqueued, directly or transitively, by firing (state, eventName). Includes the start only when a cycle returns to it.
    public IReadOnlySet<PossibilityNode> Reachable(string state, string eventName)
    {
        var seen = new HashSet<PossibilityNode>();
        var pending = new Stack<PossibilityNode>();
        pending.Push(new PossibilityNode(state, eventName));
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var edge in _edges.Where(e => e.From == current))
                if (seen.Add(edge.To)) pending.Push(edge.To);
        }

        return seen;
    }

    private static string Show(PossibilityNode n) => $"{n.State}/{n.Event}";

    // Each cycle as a list of steps; a step is all parallel edges between consecutive nodes.
    private List<List<Edge>[]> Cycles()
    {
        var result = new List<List<Edge>[]>();
        var byFrom = _edges.GroupBy(e => e.From).ToDictionary(g => g.Key, g => g.GroupBy(e => e.To).ToDictionary(t => t.Key, t => t.ToList()));
        for (var i = 0; i < _nodes.Count && result.Count < MaxCycles; i++)
            Walk(_nodes[i], _nodes[i], i, [_nodes[i]], byFrom, result);
        return result;
    }

    private void Walk(PossibilityNode start, PossibilityNode current, int startIndex, List<PossibilityNode> path,
        Dictionary<PossibilityNode, Dictionary<PossibilityNode, List<Edge>>> byFrom, List<List<Edge>[]> result)
    {
        if (!byFrom.TryGetValue(current, out var next)) return;
        foreach (var (target, _) in next.OrderBy(t => t.Key.State, StringComparer.Ordinal).ThenBy(t => t.Key.Event, StringComparer.Ordinal))
        {
            if (result.Count >= MaxCycles) return;
            if (target == start)
            {
                result.Add([.. path.Zip(path.Skip(1).Append(start), (a, b) => byFrom[a][b])]);
                continue;
            }

            if (_nodes.IndexOf(target) < startIndex || path.Contains(target)) continue;
            path.Add(target);
            Walk(start, target, startIndex, path, byFrom, result);
            path.RemoveAt(path.Count - 1);
        }
    }

    // Mirrors Engine.Produced: every commit yields `moved` in the final state, `entered` only when the state changed.
    private static IEnumerable<Edge> EdgesOf(ActionDefinition action, List<PossibilityNode> actionNodes)
    {
        var source = new PossibilityNode(action.From, action.On.Name);
        var actionGuard = action.If is { Count: > 0 };
        var transitions = (action.Do ?? []).Where(c => c.Name == "transition" && Input(c, "to") is not null).ToList();

        if (transitions.Count == 0 || transitions.Any(t => t.If is not null))
            foreach (var n in StateNodes(action.From, action.From, actionNodes))
                yield return new Edge(source, n, action.Name, actionGuard);
        foreach (var call in transitions)
            foreach (var n in StateNodes(Literal(Input(call, "to")), action.From, actionNodes))
                yield return new Edge(source, n, action.Name, actionGuard || call.If is not null);

        foreach (var call in (action.Before ?? []).Concat(action.Do ?? []))
            foreach (var target in EmitTargets(call, action.From, actionNodes))
                yield return new Edge(source, target, action.Name, actionGuard || call.If is not null);
    }

    // state null = `$var` wildcard.
    private static IEnumerable<PossibilityNode> StateNodes(string? state, string from, List<PossibilityNode> actionNodes)
    {
        if (state is null) return actionNodes.Where(n => n.Event is "moved" or "entered");
        return state == from ? [new(state, "moved")] : [new(state, "moved"), new(state, "entered")];
    }

    private static IEnumerable<PossibilityNode> EmitTargets(CommandCall call, string from, List<PossibilityNode> actionNodes)
    {
        switch (call.Name)
        {
            case "emit":
                var name = Input(call, "event");
                if (name is null) return [];
                return Literal(name) is { } literal ? [new(from, literal)] : actionNodes;
            case "emit-to":
                var evt = Input(call, "event");
                if (evt is null) return [];
                return Literal(evt) is { } target ? actionNodes.Where(n => n.Event == target) : actionNodes;
            default:
                return [];
        }
    }

    private static object? Input(CommandCall call, string key) =>
        call.Inputs is not null && call.Inputs.TryGetValue(key, out var v) ? v ?? "" : null;

    private static string? Literal(object? value) =>
        value is string s && !s.StartsWith('$') ? s : null;
}
