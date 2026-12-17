using System.Collections;
using System.Globalization;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// Reads commands that turn a value into a veto; see Contracts/Surface.cs.
public sealed class GateCommands : ICommandSource
{
    public IEnumerable<CommandSpec> Specs() =>
    [
        new("require", Effect.Reads, null, (c, _) => Task.FromResult(Require(c))),
        new("require-empty", Effect.Reads, null, (c, _) => Task.FromResult(RequireEmpty(c))),
        new("part-holds", Effect.Reads, null, PartHolds),
    ];

    private static Outcome<CommandResult> Require(CommandContext c)
    {
        if (MissingAny(c, "value", "code") is { } missing) return missing;
        if (c.Inputs["value"] is true) return Ok();
        var code = Text(c.Inputs["code"]);
        var message = c.Inputs.TryGetValue("message", out var m) && m is not null ? Text(m) : code;
        return Outcome<CommandResult>.Fail(code, message);
    }

    // part-holds(constraints): true when the item meets every constraint (the checker that runs on write); else false, with the
    // first failing constraint's message as the reason.
    private static async Task<Outcome<CommandResult>> PartHolds(CommandContext c, CancellationToken ct)
    {
        if (MissingAny(c, "constraints") is { } missing) return missing;
        var constraints = c.Inputs["constraints"] is IEnumerable raw and not string ? raw.Cast<object?>().Select(Constraints.FromTree).ToList() : [];
        if (constraints.Count == 0 || constraints.Any(x => x is null)) return Outcome<CommandResult>.Fail("invalid-input", "Input 'constraints' must be a list of constraints.");
        var broken = await Constraints.CheckAll(constraints!, c.Item, c.Items, ct, OutputSchema.Failures);
        return new Outcome<CommandResult>.Ok(broken is null ? new CommandResult(true) : new CommandResult(false, broken.Message));
    }

    private static Outcome<CommandResult> RequireEmpty(CommandContext c)
    {
        if (MissingAny(c, "list", "code") is { } missing) return missing;
        var problems = Items(c.Inputs["list"]);
        return problems.Count == 0
            ? Ok()
            : Outcome<CommandResult>.Fail(Text(c.Inputs["code"]), string.Join("; ", problems));
    }

    private static Outcome<CommandResult>? MissingAny(CommandContext c, params string[] names) =>
        names.FirstOrDefault(n => !c.Inputs.ContainsKey(n)) is { } name
            ? Outcome<CommandResult>.Fail("missing-input", $"Missing input '{name}'.")
            : null;

    private static List<string> Items(object? value) => value switch
    {
        null => [],
        string s => s.Length == 0 ? [] : [s],
        IEnumerable list => [.. list.Cast<object?>().Select(Text)],
        _ => [Text(value)],
    };

    private static string Text(object? o) => Convert.ToString(o, CultureInfo.InvariantCulture) ?? "";

    private static Outcome<CommandResult> Ok() => new Outcome<CommandResult>.Ok(new CommandResult(true));
}
