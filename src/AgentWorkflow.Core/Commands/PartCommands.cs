using AgentWorkflow.Core.Contracts;

using static AgentWorkflow.Core.Commands.OutputValues;

namespace AgentWorkflow.Core.Commands;

// Commands over one part, named by the `part` input. The loader adds what the part's declaration says (`info`, `bind`, `globs`),
// so no part is named here.
//   part-has(part, info?, value?)          Reads   bool: the part is present and not blank or empty; with `value`, an array part
//                                                  holds an entry equal to it
//   part-add(part, value, bind)            Writes  adds the value (an entry or a list of them) to an array part, each only if absent;
//                                                  aw-mint keys new entries
//   part-set(part, value, bind, globs?)    Writes  replaces the part; with `globs` each entry must be a repo-relative glob (invalid-scope)
// The planner validates every written part against its schema afterwards.
public sealed class PartCommands : ICommandSource
{
    public IEnumerable<CommandSpec> Specs() =>
    [
        new("part-has", Effect.Reads, null, (c, _) => Task.FromResult(Has(c))),
        new("part-add", Effect.Writes, null, (c, _) => Task.FromResult(Add(c))),
        new("part-set", Effect.Writes, null, (c, _) => Task.FromResult(Set(c))),
    ];

    private static Outcome<CommandResult> Has(CommandContext c)
    {
        if (Part(c) is not { } part) return Missing("part");
        var info = c.Inputs.GetValueOrDefault("info");
        var bag = Constraints.Bag(c.Item.Fields, new Dictionary<string, object?>(StringComparer.Ordinal) { [part] = Normalize(info) });
        var current = bag.GetValueOrDefault(part);
        if (c.Inputs.TryGetValue("value", out var wanted) && wanted is not null)
            return List(current)?.Any(e => Same(e, wanted) || Text(e) == Text(wanted)) == true
                ? Ok(true)
                : new Outcome<CommandResult>.Ok(new CommandResult(false, $"part '{part}' has no entry '{Text(wanted)}'"));
        var present = current switch
        {
            null => false,
            string s => !string.IsNullOrWhiteSpace(s),
            _ when IsMap(current) => Map(current)!.Count > 0,
            _ when IsList(current) => List(current)!.Count > 0,
            _ => true,
        };
        return present ? Ok(true) : new Outcome<CommandResult>.Ok(new CommandResult(false, $"part '{part}' is empty or missing"));
    }

    private static Outcome<CommandResult> Add(CommandContext c)
    {
        if (Part(c) is not { } part) return Missing("part");
        if (!c.Inputs.TryGetValue("value", out var value) || value is null) return Missing("value");
        var bind = Map(c.Inputs.GetValueOrDefault("bind"))?.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal)
            ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        bind["op"] = PartOperator.Union;
        return Write(c, bind, part, List(value) ?? [value]);
    }

    private static Outcome<CommandResult> Set(CommandContext c)
    {
        if (Part(c) is not { } part) return Missing("part");
        if (!c.Inputs.TryGetValue("value", out var value) || value is null) return Missing("value");
        var bind = c.Inputs.GetValueOrDefault("bind");
        if (c.Inputs.GetValueOrDefault("globs") is true or "true")
        {
            var scope = FileScope.Create((List(value) ?? [value]).Select(Text));
            if (!scope.IsOk) return Outcome<CommandResult>.Fail(scope.Violation!);
            c.Writes.Add(new SetField(part, FileScope.Encode(scope.Value!)));
            return Ok(null);
        }
        return Write(c, bind, part, value);
    }

    // Applies the bind with the part's stored high-water as the mint floor, and records a raised high-water in `minted`.
    private static Outcome<CommandResult> Write(CommandContext c, object? bind, string part, object? value)
    {
        var stored = c.Item.Fields.GetValueOrDefault(SystemParts.Minted);
        var floor = OutputWriteCommands.MintedFloor(Map(stored)?.FirstOrDefault(p => p.Key == part).Value);
        var top = floor;
        var written = OutputWriteCommands.Apply(bind, part, c.Item.Fields.GetValueOrDefault(part), value, floor, m => top = m);
        if (!written.IsOk) return Outcome<CommandResult>.Fail(written.Violation!);
        c.Writes.Add(new SetField(part, written.Value));
        if (OutputWriteCommands.RaisedMinted(stored, part, floor, top) is { } raised) c.Writes.Add(new SetField(SystemParts.Minted, raised));
        return Ok(null);
    }

    private static IReadOnlyDictionary<string, object?>? Normalize(object? info) =>
        Map(info)?.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

    private static string? Part(CommandContext c) =>
        c.Inputs.TryGetValue("part", out var v) && v is string s && s.Length > 0 ? s : null;

    private static Outcome<CommandResult> Ok(object? value) => new Outcome<CommandResult>.Ok(new CommandResult(value));

    private static Outcome<CommandResult> Missing(string name) => Outcome<CommandResult>.Fail("missing-input", $"Missing input '{name}'.");
}
