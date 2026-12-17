using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// Moves `role` could make now; see Contracts/Surface.cs.
// Fire plus the read-only moves query WorkflowService needs; Engine and PlanningEngine both implement it.
public interface IMovesEngine : IFireEngine
{
    Task<Outcome<IReadOnlyList<AvailableMove>>> Available(
        string itemId, string role, IReadOnlyDictionary<string, object?> data, CancellationToken ct);

    Task<Outcome<IReadOnlyList<MoveExplanation>>> Explain(
        string itemId, string role, IReadOnlyDictionary<string, object?> data, CancellationToken ct);
}

internal sealed partial class Engine : IMovesEngine
{
    public async Task<Outcome<IReadOnlyList<AvailableMove>>> Available(
        string itemId, string role, IReadOnlyDictionary<string, object?> data, CancellationToken ct)
    {
        using var step = Tracer?.Begin(EngineSteps.Guards);
        var fetched = await store.Fetch(itemId, ct);
        if (!fetched.IsOk) return Outcome<IReadOnlyList<AvailableMove>>.Fail(fetched.Violation!);
        var item = fetched.Value;
        if (item is null) return Outcome<IReadOnlyList<AvailableMove>>.Fail("unknown-item", $"Unknown item '{itemId}'.");

        var moves = new List<AvailableMove>();
        foreach (var action in actions.Where(a => a.From == item.State && AppliesTo(a, item) && a.Roles.Contains(role)))
        {
            // Every guard runs: an unresolved input must not hide a later guard that denies the move.
            var bag = new Dictionary<string, object?>(data);
            var denied = false;
            var verified = true;
            foreach (var guard in action.If ?? [])
            {
                var pass = await Guard(guard, item, role, bag, ct);
                if (pass.IsOk && !pass.Value) { denied = true; break; }
                if (pass.IsOk) continue;
                if (IsRefusal(pass.Violation!)) { denied = true; break; }
                if (pass.Violation!.Code != "unresolved-input") return Outcome<IReadOnlyList<AvailableMove>>.Fail(pass.Violation);
                verified = false;
            }
            if (denied) continue;
            moves.Add(new AvailableMove(action.Name, action.On.Name, action.On.Data, Verified: verified, Requirements.Of(action)));
        }
        return new Outcome<IReadOnlyList<AvailableMove>>.Ok(moves);
    }
}

internal sealed partial class Engine
{
    // Same candidates as Available, but no guard stops the walk: each one that refuses is named. A false guard carries its check's own code
    // and names the command; a link guard keeps its own code and message; a guard that cannot run is reported as it failed.
    public async Task<Outcome<IReadOnlyList<MoveExplanation>>> Explain(
        string itemId, string role, IReadOnlyDictionary<string, object?> data, CancellationToken ct)
    {
        using var step = Tracer?.Begin(EngineSteps.Guards);
        var fetched = await store.Fetch(itemId, ct);
        if (!fetched.IsOk) return Outcome<IReadOnlyList<MoveExplanation>>.Fail(fetched.Violation!);
        var item = fetched.Value;
        if (item is null) return Outcome<IReadOnlyList<MoveExplanation>>.Fail("unknown-item", $"Unknown item '{itemId}'.");

        var moves = new List<MoveExplanation>();
        foreach (var action in actions.Where(a => a.From == item.State && AppliesTo(a, item) && a.Roles.Contains(role)))
        {
            var blockers = await Blockers(action, item, role, new Dictionary<string, object?>(data), ct);
            moves.Add(new MoveExplanation(new AvailableMove(action.Name, action.On.Name, action.On.Data, blockers.Count == 0, Requirements.Of(action)), blockers));
        }
        return new Outcome<IReadOnlyList<MoveExplanation>>.Ok(moves);
    }
}

// Fallback when the command gives no reason: the guard's literal inputs, so the author sees what it expected.
internal sealed partial class Engine
{
    // Walks every guard of the action; each one that refuses is a blocker. Shared by Explain and the refusal a submit reports.
    private async Task<List<Violation>> Blockers(ActionDefinition action, ItemSnapshot item, string role, Dictionary<string, object?> bag, CancellationToken ct)
    {
        var blockers = new List<Violation>();
        foreach (var guard in action.If ?? [])
        {
            var (pass, why, code) = await Judge(guard, item, role, bag, ct);
            if (pass.IsOk && pass.Value) continue;
            if (pass.IsOk) blockers.Add(new Violation(code, NotMet(guard, why), item.Id, Refusal: true) { Rules = [guard.Name] });
            else if (pass.Violation!.Code != "unresolved-input") blockers.Add(pass.Violation);
        }
        return blockers;
    }

    private static string NotMet(CommandCall guard, string? why)
    {
        if (why is not null) return $"Condition '{guard.Name}' is not met: {why}.";
        var inputs = (guard.Inputs ?? new Dictionary<string, object?>()).Where(kv => kv.Value is not string s || !s.StartsWith('$')).ToList();
        return inputs.Count == 0
            ? $"Condition '{guard.Name}' is not met."
            : $"Condition '{guard.Name}' is not met (expected {string.Join(", ", inputs.Select(kv => $"{kv.Key}={Show(kv.Value)}"))}).";
    }

    private static string Show(object? v) => v switch
    {
        string s => s,
        global::System.Collections.IEnumerable list when v is not string => "[" + string.Join(", ", list.Cast<object?>()) + "]",
        _ => Convert.ToString(v, global::System.Globalization.CultureInfo.InvariantCulture) ?? "",
    };
}

// What a submit must carry, read from the guards (`output-requires` keys, `output-valid` schema) and the `write-parts` binds.
public static class Requirements
{
    public static MoveRequires? Of(ActionDefinition action)
    {
        var fields = Names(action.If, "output-requires", "keys");
        var schema = action.If?.FirstOrDefault(c => c.Name == "output-valid")?.Inputs?.GetValueOrDefault("schema") as IReadOnlyDictionary<string, object?>;
        var binds = (action.Do ?? []).Where(c => c.Name == "write-parts")
            .SelectMany(c => c.Inputs?.GetValueOrDefault("binds") as System.Collections.IEnumerable is { } list ? list.Cast<object?>() : [])
            .OfType<IReadOnlyDictionary<string, object?>>()
            .Select(b => new MoveBind(b.GetValueOrDefault("property") as string ?? "", b.GetValueOrDefault("part") as string ?? "", b.GetValueOrDefault("mode") as string ?? ""))
            .ToList();
        var bound = binds.Select(b => b.Property).ToHashSet(StringComparer.Ordinal);
        var data = (schema?.GetValueOrDefault("properties") as IReadOnlyDictionary<string, object?>)?.Keys.Where(p => !bound.Contains(p)).ToList() ?? [];
        return fields.Count == 0 && binds.Count == 0 && schema is null ? null : new MoveRequires(fields, schema, binds, data);
    }

    private static List<string> Names(IReadOnlyList<CommandCall>? calls, string command, string input) =>
        [.. calls?.Where(c => c.Name == command).SelectMany(c => c.Inputs?.GetValueOrDefault(input) switch
        {
            string s => s.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            System.Collections.IEnumerable list => list.Cast<object?>().OfType<string>(),
            _ => [],
        }) ?? []];
}
