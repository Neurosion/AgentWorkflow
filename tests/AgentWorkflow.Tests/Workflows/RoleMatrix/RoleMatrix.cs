using AgentWorkflow.Core.Tests;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;

namespace AgentWorkflow.Tests.Workflows.RoleMatrix;

// One (type, state, trigger, role) cell. Named: the definition lists the role on an action for that cell.
internal sealed record RoleCase(string Type, string State, string Trigger, string Role, bool Named);

// Derives the role matrix from a workflow definition and checks the engine against it: a named role is never role-denied and sees the
// move in get_item; an unnamed role is refused and the item is left unchanged; terminal states list no leaving move.
internal static class RoleMatrix
{
    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private const string System = "system";

    private static string? TriggerOf(ActionDefinition a) =>
        a.On.Name == "submit" && a.On.Data is { } d && d.TryGetValue("trigger", out var t) ? t as string : null;

    // Every cell of a submit-trigger action: each role the definition names for it, plus each other role it names elsewhere.
    public static IReadOnlyList<RoleCase> Cases(CombinedDefinition def)
    {
        var submits = def.Actions.Where(a => a.Type is not null && TriggerOf(a) is not null).ToList();
        var allRoles = def.Actions.SelectMany(a => a.Roles).Where(r => r != System).Distinct().Order().ToList();
        var result = new List<RoleCase>();
        foreach (var g in submits.GroupBy(a => (a.Type!, a.From, Trigger: TriggerOf(a)!)))
        {
            var named = g.SelectMany(a => a.Roles).ToHashSet();
            foreach (var role in allRoles)
                result.Add(new RoleCase(g.Key.Item1, g.Key.From, g.Key.Trigger, role, named.Contains(role)));
        }
        return result;
    }

    // Returns one message per broken expectation; empty means the engine matches the definition.
    public static async Task<IReadOnlyList<string>> VerifyAsync(CombinedDefinition expected, string workflowPath, CancellationToken ct)
    {
        var problems = new List<string>();
        var clock = new FixedClock();
        var catalog = SampleRepo.Catalog();
        var cases = Cases(expected);
        var n = 0;
        // One store and one world for every cell: building the world loads and compiles the workflow, which dominates the per-cell cost. Item ids are unique per cell.
        var store = new InMemoryStateStore();
        var world = EngineWorld.Build(store, store, new InMemoryPlanLog(), workflowPath, clock: clock, catalog: catalog);
        if (!world.IsOk) return [$"build: {world.Violation?.Code}: {world.Violation?.Message}"];
        foreach (var c in cases)
        {
            var id = $"M-{++n}";
            var fields = new Dictionary<string, object?>
            {
                [HierarchyFields.Type] = c.Type,
                ["title"] = id,
                [LeaseFields.ClaimedBy] = "actor-1",
                [LeaseFields.Expires] = "2030-01-01T01:00:00.0000000+00:00",
            };
            store.Seed(new ItemSnapshot(id, c.State, fields, 0));
            var before = await store.Get(id, ct);
            var engine = new PlanningEngine(store, expected.Registry, expected.Actions, new InMemoryPlanLog(), expected.ToEngineOptions(clock));
            var data = new Dictionary<string, object?> { ["trigger"] = c.Trigger, ["actor"] = "actor-1", ["output"] = new Dictionary<string, object?>() };
            var fired = await engine.Fire(new Event("submit", id, c.Role, data), ct);
            var label = $"{c.Type}/{c.State}/{c.Trigger}/{c.Role}";

            if (c.Named && !fired.IsOk && fired.Violation!.Code == ViolationCode.RoleDenied) problems.Add($"{label}: named role refused as role-denied");
            if (!c.Named)
            {
                if (fired.IsOk) problems.Add($"{label}: unnamed role was allowed");
                else
                {
                    var after = await store.Get(id, ct);
                    if (after!.State != before!.State || after.Fields.Count != before.Fields.Count) problems.Add($"{label}: refused but item changed");
                }
            }
        }
        foreach (var c in cases.Where(x => x.Role != System).GroupBy(x => (x.Type, x.State)).Select(g => g.First()))
            problems.AddRange(await MovesProblems(cases.Where(x => x.Type == c.Type && x.State == c.State).ToList(), expected, world.Value!, store, ct));
        return problems;
    }

    // get_item lists the trigger exactly when the role is named; terminal states list no non-side move.
    private static async Task<IReadOnlyList<string>> MovesProblems(
        IReadOnlyList<RoleCase> cell, CombinedDefinition def, EngineWorld world, InMemoryStateStore store, CancellationToken ct)
    {
        var problems = new List<string>();
        var first = cell[0];
        foreach (var role in cell.Select(x => x.Role).Distinct())
        {
            var id = $"G-{first.Type}-{first.State}-{role}";
            store.Seed(new ItemSnapshot(id, first.State, new Dictionary<string, object?>
            {
                [HierarchyFields.Type] = first.Type,
                ["title"] = "m",
                [LeaseFields.ClaimedBy] = "actor-1",
                [LeaseFields.Expires] = "2030-01-01T01:00:00.0000000+00:00",
            }, 0));
            var read = await world.Reader.GetItem(id, false, null, null, role, "actor-1", ct);
            if (!read.IsOk) { problems.Add($"get_item {first.Type}/{first.State}/{role}: {read.Violation?.Code}"); continue; }
            var listed = read.Value!.Moves.Select(m => m.Trigger).ToHashSet();
            foreach (var c in cell.Where(x => x.Role == role))
                if (listed.Contains(c.Trigger) != c.Named) problems.Add($"moves {c.Type}/{c.State}/{c.Trigger}/{role}: listed={listed.Contains(c.Trigger)} named={c.Named}");
            if (def.Terminal is { } t && t.TryGetValue(first.Type, out var states) && states.Contains(first.State) && read.Value!.Moves.Any(m => m.Side != true))
                problems.Add($"terminal {first.Type}/{first.State}/{role}: lists moves");
        }
        return problems;
    }
}
