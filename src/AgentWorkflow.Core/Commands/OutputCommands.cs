using static AgentWorkflow.Core.Commands.OutputValues;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// Structured-output commands; see Contracts/Items.cs (OutputCommands).
public sealed class OutputCommands : ICommandSource
{
    public IEnumerable<CommandSpec> Specs() =>
    [
        Reader("output-requires", Requires),
        Reader("output-valid", c => Violations(c).Map(p => new CommandResult(p.Count == 0, p.Count == 0 ? null : string.Join("; ", p.Take(3))))),
        Reader("output-violations", c => Violations(c).Map(p => new CommandResult(p))),
        Writer("create-children", CreateChildren),
        Reader("review-coverage", c => Review(c).Map(p => new CommandResult(p.Count == 0))),
        Reader("review-problems", c => Review(c).Map(p => new CommandResult((IReadOnlyList<string>)p))),
    ];

    // ---- Reads ----

    private static Outcome<CommandResult> Requires(CommandContext c)
    {
        var keys = Input(c, "keys");
        var output = Input(c, "output");
        if (!keys.IsOk) return Outcome<CommandResult>.Fail(keys.Violation!);
        if (!output.IsOk) return Outcome<CommandResult>.Fail(output.Violation!);
        if (Names(keys.Value) is not { } names) return Bad<CommandResult>("keys must be a list or comma-separated string.");
        var missing = names.Where(n => !(IsMap(output.Value) && TryGet(output.Value, n, out var v) && Present(v))).ToList();
        return missing.Count == 0
            ? Ok(true)
            : new Outcome<CommandResult>.Ok(new CommandResult(false, $"missing from the output: {string.Join(", ", missing)}"));
    }

    private static bool Present(object? v) => v switch
    {
        null => false,
        string s => !string.IsNullOrWhiteSpace(s),
        _ when IsList(v) => List(v)!.Count > 0,
        _ => true,
    };

    private static Outcome<IReadOnlyList<string>> Violations(CommandContext c)
    {
        var output = Input(c, "output");
        var schema = Input(c, "schema");
        if (!output.IsOk) return Outcome<IReadOnlyList<string>>.Fail(output.Violation!);
        if (!schema.IsOk) return Outcome<IReadOnlyList<string>>.Fail(schema.Violation!);
        return OutputSchema.Check(output.Value, schema.Value);
    }

    private static Outcome<List<string>> Review(CommandContext c)
    {
        var criteria = IdList(c, "criteria");
        var met = IdList(c, OutputReview.Met);
        var unmet = IdList(c, OutputReview.Unmet);
        foreach (var o in new[] { criteria, met, unmet })
            if (!o.IsOk) return Outcome<List<string>>.Fail(o.Violation!);
        c.Inputs.TryGetValue("reasons", out var reasons);
        if (reasons is not null && !IsMap(reasons)) return Bad<List<string>>("reasons must be a map of id to text.");
        return new Outcome<List<string>>.Ok(OutputReview.Problems(criteria.Value!, met.Value!, unmet.Value!, reasons));
    }

    private static Outcome<List<string>> IdList(CommandContext c, string name)
    {
        if (!c.Inputs.TryGetValue(name, out var v)) return Missing<List<string>>(name);
        if (v is null) return new Outcome<List<string>>.Ok([]);
        return Names(v) is { } ids ? new Outcome<List<string>>.Ok(ids) : Bad<List<string>>($"{name} must be a list.");
    }

    // ---- Writes ----

    private static Outcome<WriteOp[]> CreateChildren(CommandContext c)
    {
        var items = Input(c, "items");
        var state = Input(c, "state");
        if (!items.IsOk) return Outcome<WriteOp[]>.Fail(items.Violation!);
        if (!state.IsOk) return Outcome<WriteOp[]>.Fail(state.Violation!);
        if (List(items.Value) is not { } entries) return Bad<WriteOp[]>("items must be a list.");
        var parent = c.Inputs.TryGetValue("parent", out var p) && p is not null ? Text(p) : c.Item.Id;
        var ops = new List<WriteOp>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < entries.Count; i++)
        {
            var op = Child(entries[i], i, parent, Text(state.Value), seen);
            if (!op.IsOk) return Outcome<WriteOp[]>.Fail(op.Violation!);
            ops.Add(op.Value!);
        }
        return new Outcome<WriteOp[]>.Ok([.. ops]);
    }

    private static Outcome<WriteOp> Child(object? entry, int index, string parent, string state, HashSet<string> seen)
    {
        if (!IsMap(entry)) return Bad<WriteOp>($"items[{index}] must be an object.");
        if (!TryGet(entry, "key", out var raw) || raw is null || string.IsNullOrWhiteSpace(Text(raw)))
            return Outcome<WriteOp>.Fail("missing-key", $"items[{index}] has no 'key'.");
        var key = Text(raw);
        if (!ValidKey(key)) return Outcome<WriteOp>.Fail("invalid-key", $"items[{index}].key '{key}' must use letters, digits and '-'.");
        if (!seen.Add(key)) return Outcome<WriteOp>.Fail("duplicate-key", $"items[{index}].key '{key}' is used twice.");
        var fields = Map(entry)!.Where(e => e.Key != "key").ToDictionary(e => e.Key, e => e.Value);
        fields["parent"] = parent;
        return new Outcome<WriteOp>.Ok(new CreateItem($"{parent}.{key}", state, fields));
    }

    private static bool ValidKey(string key) => key.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-');

    // ---- plumbing ----

    private static Outcome<object?> Input(CommandContext c, string name) =>
        c.Inputs.TryGetValue(name, out var v) ? new Outcome<object?>.Ok(v) : Missing<object?>(name);

    private static Outcome<T> Missing<T>(string name) => Outcome<T>.Fail("missing-input", $"Missing input '{name}'.");

    private static Outcome<T> Bad<T>(string message) => Outcome<T>.Fail("invalid-input", message);

    private static Outcome<CommandResult> Ok(object? value) => new Outcome<CommandResult>.Ok(new CommandResult(value));

    private static CommandSpec Reader(string name, Func<CommandContext, Outcome<CommandResult>> run) =>
        new(name, Effect.Reads, null, (c, _) => Task.FromResult(run(c)));

    private static CommandSpec Writer(string name, Func<CommandContext, Outcome<WriteOp[]>> build, params FacetRequirement[] needs) =>
        new(name, Effect.Writes, null, (c, _) => Task.FromResult(Apply(c, build(c))), needs);

    private static Outcome<CommandResult> Apply(CommandContext c, Outcome<WriteOp[]> ops)
    {
        if (!ops.IsOk) return Outcome<CommandResult>.Fail(ops.Violation!);
        foreach (var op in ops.Value!) c.Writes.Add(op);
        return Ok(null);
    }
}

file static class OutcomeMap
{
    public static Outcome<CommandResult> Map<T>(this Outcome<T> o, Func<T, CommandResult> f) =>
        o.IsOk ? new Outcome<CommandResult>.Ok(f(o.Value!)) : Outcome<CommandResult>.Fail(o.Violation!);
}
