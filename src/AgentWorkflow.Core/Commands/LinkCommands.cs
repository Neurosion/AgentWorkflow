using System.Globalization;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// Commands over the Relations facet; each declares it in Requires.
//   has-link(kind[, target])        Reads   bool: any link of that kind (to that target)
//   add-link(kind, target)          Writes  adds the link if absent
//   links-in(kind, states)          Reads   bool: every target of that kind exists and is in one of states (none => true)
public sealed class LinkCommands : ICommandSource
{
    private static readonly FacetRequirement[] Needs = [FacetRequirement.Of<Relations>()];

    public IEnumerable<CommandSpec> Specs() =>
    [
        new("has-link", Effect.Reads, null, (c, _) => Task.FromResult(HasLink(c)), Needs),
        new("add-link", Effect.Writes, null, (c, _) => Task.FromResult(AddLink(c)), Needs),
        new("links-in", Effect.Reads, null, LinksIn, Needs),
    ];

    private static Outcome<CommandResult> HasLink(CommandContext c)
    {
        if (!Input(c, "kind", out var kind)) return Missing("kind");
        var rel = c.Item.Read<Relations>();
        if (!rel.IsOk) return Outcome<CommandResult>.Fail(rel.Violation!);
        var targets = rel.Value!.Targets(kind);
        return Ok(Input(c, "target", out var target) ? targets.Contains(target) : targets.Count > 0);
    }

    private static Outcome<CommandResult> AddLink(CommandContext c)
    {
        if (!Input(c, "kind", out var kind)) return Missing("kind");
        if (!Input(c, "target", out var target)) return Missing("target");
        var rel = c.Item.Read<Relations>();
        if (!rel.IsOk) return Outcome<CommandResult>.Fail(rel.Violation!);
        c.Writes.Add(Facets.Set(rel.Value!.Add(kind, target)));
        return Ok(null);
    }

    private static async Task<Outcome<CommandResult>> LinksIn(CommandContext c, CancellationToken ct)
    {
        if (!Input(c, "kind", out var kind)) return Missing("kind");
        if (!c.Inputs.TryGetValue("states", out var raw) || raw is null) return Missing("states");
        var states = (raw is string s ? [s] : raw is System.Collections.IEnumerable e ? e.Cast<object?>().Select(Text) : [Text(raw)]).ToHashSet();
        var rel = c.Item.Read<Relations>();
        if (!rel.IsOk) return Outcome<CommandResult>.Fail(rel.Violation!);
        var targets = rel.Value!.Targets(kind);
        if (targets.Count == 0) return Ok(true);
        if (c.Items is null) return Outcome<CommandResult>.Fail("no-index", "links-in needs an item index.");
        var reads = new ItemReads(c.Items);
        foreach (var t in targets)
        {
            var fetched = await reads.Fetch(t, ct);
            if (!fetched.IsOk) return Outcome<CommandResult>.Fail(fetched.Violation!);
            if (fetched.Value is not { } item || !states.Contains(item.State)) return Ok(false);
        }
        return Ok(true);
    }

    private static bool Input(CommandContext c, string name, out string value)
    {
        value = c.Inputs.TryGetValue(name, out var v) && v is not null ? Text(v) : "";
        return value.Length > 0;
    }

    private static string Text(object? o) => Convert.ToString(o, CultureInfo.InvariantCulture) ?? "";

    private static Outcome<CommandResult> Ok(object? value) => new Outcome<CommandResult>.Ok(new CommandResult(value));

    private static Outcome<CommandResult> Missing(string name) => Outcome<CommandResult>.Fail("missing-input", $"Missing input '{name}'.");
}
