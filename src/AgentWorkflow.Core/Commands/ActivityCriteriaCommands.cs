using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// Commands over the Activities facet; each declares it in Requires.
//   log-activity(kind, outcome[, note, ref])        Writes  appends an unresolved record by the acting user at now
//   resolve-activities(kind[, outcome])             Writes  resolves matching unresolved records
//   resolve-cited(output, kinds[, also])            Writes  (also = kinds resolved without citing) output.resolved must name the ref of every open record of the kinds, and only those; resolves them
//   has-unresolved(kind[, outcome])                 Reads   bool
public sealed class ActivityCriteriaCommands(IClock clock) : ICommandSource
{
    private static readonly FacetRequirement[] ActivityNeeds = [FacetRequirement.Of<Activities>()];

    public IEnumerable<CommandSpec> Specs() =>
    [
        new("log-activity", Effect.Writes, null, (c, _) => Task.FromResult(Log(c)), ActivityNeeds),
        new("resolve-activities", Effect.Writes, null, (c, _) => Task.FromResult(Resolve(c)), ActivityNeeds),
        new("resolve-cited", Effect.Writes, null, (c, _) => Task.FromResult(ResolveCited(c)), ActivityNeeds),
        new("has-unresolved", Effect.Reads, null, (c, _) => Task.FromResult(Unresolved(c)), ActivityNeeds),
        new("no-unresolved", Effect.Reads, null, (c, _) => Task.FromResult(NoUnresolved(c)), ActivityNeeds),
    ];

    private Outcome<CommandResult> Log(CommandContext c)
    {
        if (Text(c, "kind") is not { } kind) return Missing("kind");
        if (Text(c, "outcome") is not { } outcome) return Missing("outcome");
        var all = c.Item.Read<Activities>();
        if (!all.IsOk) return Outcome<CommandResult>.Fail(all.Violation!);
        c.Writes.Add(Facets.Set(all.Value!.Append(new(kind, outcome, Text(c, "note"), c.Actor, clock.UtcNow, null, Text(c, "ref")))));
        return Ok(null);
    }

    private Outcome<CommandResult> Resolve(CommandContext c)
    {
        if (Text(c, "kind") is not { } kind) return Missing("kind");
        var all = c.Item.Read<Activities>();
        if (!all.IsOk) return Outcome<CommandResult>.Fail(all.Violation!);
        c.Writes.Add(Facets.Set(all.Value!.Resolve(kind, Text(c, "outcome"), clock.UtcNow)));
        return Ok(null);
    }

    // Product `resolves: {kind, cite: each}`: a record with no ref cannot be named, so it blocks the submit. Nothing resolves on a refusal.
    private Outcome<CommandResult> ResolveCited(CommandContext c)
    {
        var kinds = c.Inputs.GetValueOrDefault("kinds") is { } k ? OutputValues.Names(k) : null;
        if (kinds is null || kinds.Count == 0) return Missing("kinds");
        var all = c.Item.Read<Activities>();
        if (!all.IsOk) return Outcome<CommandResult>.Fail(all.Violation!);
        var also = c.Inputs.GetValueOrDefault("also") is { } a0 ? OutputValues.Names(a0) ?? [] : [];
        var named = new List<string>();
        var output = c.Inputs.GetValueOrDefault("output");
        if (OutputValues.TryGet(output, "resolved", out var raw) && raw is not null)
        {
            var list = OutputValues.List(raw);
            if (list is null || list.Any(e => e is not string { } r || string.IsNullOrWhiteSpace(r)))
                return Outcome<CommandResult>.Fail("invalid-input", "'resolved' must be a list of refs.");
            named.AddRange(list.Cast<string>());
        }
        var items = all.Value!.Items;
        var open = Enumerable.Range(0, items.Count).Where(i => !items[i].IsResolved && kinds.Contains(items[i].Kind)).ToList();
        var problems = open.Where(i => items[i].Ref is not { } r || !named.Contains(r))
            .Select(i => $"Open {items[i].Kind} '{items[i].Ref ?? "(no ref)"}' must be named in 'resolved'.")
            .Concat(named.Distinct().Where(n => !open.Any(i => items[i].Ref == n)).Select(n => $"'{n}' is not an open record this stage resolves."))
            .ToList();
        if (problems.Count > 0) return Outcome<CommandResult>.Fail("invalid-input", string.Join(" ", problems));
        var now = clock.UtcNow;
        c.Writes.Add(Facets.Set(new Activities([.. items.Select((a, i) => open.Contains(i) || (!a.IsResolved && also.Contains(a.Kind)) ? a with { ResolvedAt = now } : a)])));
        return Ok(null);
    }

    private static Outcome<CommandResult> Unresolved(CommandContext c)
    {
        if (Text(c, "kind") is not { } kind) return Missing("kind");
        var all = c.Item.Read<Activities>();
        return all.IsOk ? Ok(all.Value!.HasUnresolved(kind, Text(c, "outcome"))) : Outcome<CommandResult>.Fail(all.Violation!);
    }

    // Negation of has-unresolved: true when no open record of the kind (and outcome, if given) exists.
    private static Outcome<CommandResult> NoUnresolved(CommandContext c)
    {
        if (Text(c, "kind") is not { } kind) return Missing("kind");
        var all = c.Item.Read<Activities>();
        return all.IsOk ? Ok(!all.Value!.HasUnresolved(kind, Text(c, "outcome"))) : Outcome<CommandResult>.Fail(all.Violation!);
    }

    private static string? Text(CommandContext c, string name) =>
        c.Inputs.TryGetValue(name, out var v) && v is string s && s.Length > 0 ? s : null;

    private static Outcome<CommandResult> Ok(object? value) => new Outcome<CommandResult>.Ok(new CommandResult(value));

    private static Outcome<CommandResult> Missing(string name) => Outcome<CommandResult>.Fail("missing-input", $"Missing input '{name}'.");
}
