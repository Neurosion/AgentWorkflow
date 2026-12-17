using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// Claim routes per role, read from the definition: an action takes items when its `do` has lease-take. Roles in order of
// first appearance; a role's routes keep action order. "system" never claims.
public static class ClaimRoutes
{
    public static IReadOnlyDictionary<string, IReadOnlyList<ClaimRoute>> For(IEnumerable<ActionDefinition> actions)
    {
        var routes = new Dictionary<string, List<ClaimRoute>>(StringComparer.Ordinal);
        foreach (var a in actions.Where(a => a.Do?.Any(c => c.Name == "lease-take") == true))
            foreach (var role in a.Roles.Where(r => r != "system"))
            {
                if (!routes.TryGetValue(role, out var list)) routes[role] = list = [];
                var route = new ClaimRoute(a.From, a.On.Name, a.On.Data);
                if (!list.Any(r => r.State == route.State && r.Event == route.Event && Same(r.Data, route.Data))) list.Add(route);
            }
        return routes.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<ClaimRoute>)kv.Value, StringComparer.Ordinal);
    }

    private static bool Same(IReadOnlyDictionary<string, object?>? a, IReadOnlyDictionary<string, object?>? b) =>
        (a?.Count ?? 0) == (b?.Count ?? 0) && (a is null || a.All(kv => b!.TryGetValue(kv.Key, out var v) && Equals(kv.Value, v)));
}
