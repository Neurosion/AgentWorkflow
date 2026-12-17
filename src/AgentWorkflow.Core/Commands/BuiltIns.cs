using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// transition(to) Writes -> SetState; set-field(name,value) Writes; emit(event,data?) Writes; field-equals(name,value) Reads -> bool.
public sealed class BuiltIns : ICommandSource
{
    public IEnumerable<CommandSpec> Specs() =>
    [
        Writer("transition", c => Require(c, "to").Map(v => new SetState(Text(v[0])))),
        Writer("set-field", c => Require(c, "name", "value").Map(v => new SetField(Text(v[0]), v[1]))),
        Writer("emit", c => Require(c, "event").Map(v => new EmitEvent(Text(v[0]), Data(c)))),
        new("field-equals", Effect.Reads, null, (c, _) => Task.FromResult(FieldEquals(c))),
        new("compare", Effect.Reads, null, (c, _) => Task.FromResult(CompareWhy(c, Compare(c)))),
    ];

    private static Outcome<CommandResult> CompareWhy(CommandContext c, Outcome<CommandResult> result) =>
        result is { IsOk: true, Value.Value: false }
            ? new Outcome<CommandResult>.Ok(new CommandResult(false, $"{Text(c.Inputs.GetValueOrDefault("left"))} {Text(c.Inputs.GetValueOrDefault("op"))} {Text(c.Inputs.GetValueOrDefault("right"))} is false"))
            : result;

    // compare(left, op, right) Reads -> bool. Numbers as double, strings ordinal.
    private static Outcome<CommandResult> Compare(CommandContext c)
    {
        var inputs = Require(c, "left", "op", "right");
        if (!inputs.IsOk) return Outcome<CommandResult>.Fail(inputs.Violation!);
        var (left, op, right) = (inputs.Value![0], Text(inputs.Value[1]), inputs.Value[2]);
        switch (op)
        {
            case "==": return Done(ValueEquals(left, right));
            case "!=": return Done(!ValueEquals(left, right));
            case "<" or "<=" or ">" or ">=":
                var order = Order(left, right);
                return order is null
                    ? Outcome<CommandResult>.Fail("not-comparable", $"Cannot order '{left}' and '{right}' with '{op}'.")
                    : Done(op switch { "<" => order < 0, "<=" => order <= 0, ">" => order > 0, _ => order >= 0 });
            default:
                return Outcome<CommandResult>.Fail("invalid-op", $"Unknown operator '{op}'.");
        }
    }

    private static Outcome<CommandResult> Done(bool b) => new Outcome<CommandResult>.Ok(new CommandResult(b));

    private static bool IsNumber(object? o) => o is long or int or double or short or byte or float or decimal;

    private static bool ValueEquals(object? a, object? b) =>
        IsNumber(a) && IsNumber(b) ? Convert.ToDouble(a) == Convert.ToDouble(b) : Equals(a, b);

    private static int? Order(object? a, object? b) => (a, b) switch
    {
        _ when IsNumber(a) && IsNumber(b) => Convert.ToDouble(a).CompareTo(Convert.ToDouble(b)),
        (string x, string y) => string.CompareOrdinal(x, y),
        _ => null,
    };

    private static CommandSpec Writer(string name, Func<CommandContext, Outcome<WriteOp>> build) =>
        new(name, Effect.Writes, null, (c, _) =>
        {
            var op = build(c);
            if (!op.IsOk) return Task.FromResult(Outcome<CommandResult>.Fail(op.Violation!));
            c.Writes.Add(op.Value!);
            return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null)));
        });

    private static Outcome<CommandResult> FieldEquals(CommandContext c)
    {
        var inputs = Require(c, "name", "value");
        if (!inputs.IsOk) return Outcome<CommandResult>.Fail(inputs.Violation!);
        var v = inputs.Value!;
        var has = c.Item.Fields.TryGetValue(Text(v[0]), out var actual);
        var equal = has && Equals(actual, v[1]);
        return new Outcome<CommandResult>.Ok(new CommandResult(equal, equal ? null : $"field '{Text(v[0])}' is {(has ? Text(actual) : "unset")}, expected {Text(v[1])}"));
    }

    private static string Text(object? o) => Convert.ToString(o) ?? "";

    private static IReadOnlyDictionary<string, object?> Data(CommandContext c) =>
        c.Inputs.TryGetValue("data", out var d) && d is IReadOnlyDictionary<string, object?> m
            ? m
            : new Dictionary<string, object?>();

    private static Outcome<object?[]> Require(CommandContext c, params string[] names)
    {
        var values = new object?[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            if (!c.Inputs.TryGetValue(names[i], out values[i]))
                return Outcome<object?[]>.Fail("missing-input", $"Missing input '{names[i]}'.");
        }
        return new Outcome<object?[]>.Ok(values);
    }
}

file static class OutcomeExt
{
    public static Outcome<WriteOp> Map(this Outcome<object?[]> o, Func<object?[], WriteOp> f) =>
        o.IsOk ? new Outcome<WriteOp>.Ok(f(o.Value!)) : Outcome<WriteOp>.Fail(o.Violation!);
}
