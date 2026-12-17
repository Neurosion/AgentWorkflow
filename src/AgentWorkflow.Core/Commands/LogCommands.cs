using System.Collections;
using System.Globalization;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// Commands over the TransitionLog facet; each declares it in Requires.
// Optional input `reset-on` (a state or a list) restarts the count when the item enters one of those states.
public sealed class LogCommands : ICommandSource
{
    // `to: return` lowers to this command. The engine stamps a move that runs it as not counted (a return is not a real entry).
    public const string Return = LogNames.Return;

    // Item field set by the entering action's `return-to`; the next `return` lands there once and clears it.
    public const string ReturnTo = LogNames.ReturnTo;

    private static readonly FacetRequirement[] Needs = [FacetRequirement.Of<TransitionLog>()];

    public IEnumerable<CommandSpec> Specs() =>
    [
        new("log-entered", Effect.Reads, null, (c, _) => Task.FromResult(Count(c, "max", (n, limit) => !Predicates.AtLeast(n, limit))), Needs),
        new("log-reached", Effect.Reads, null, (c, _) => Task.FromResult(Count(c, "min", (n, limit) => Predicates.AtLeast(n, limit))), Needs),
        new("log-origin", Effect.Reads, null, (c, _) => Task.FromResult(Origin(c)), Needs),
        new(Return, Effect.Writes, null, (c, _) => Task.FromResult(GoBack(c)), Needs),
    ];

    // log-entered(state, max): true while real entries into `state` < max (bounce cap). log-reached(state, min): true once >= min.
    private static Outcome<CommandResult> Count(CommandContext c, string limitName, Func<long, long, bool> test)
    {
        if (!c.Inputs.TryGetValue("state", out var state) || state is null) return Missing("state");
        if (!c.Inputs.TryGetValue(limitName, out var raw) || raw is null) return Missing(limitName);
        if (!long.TryParse(Text(raw), NumberStyles.None, CultureInfo.InvariantCulture, out var limit))
            return Outcome<CommandResult>.Fail("invalid-input", $"Input '{limitName}' must be a non-negative integer: '{raw}'.");
        var log = c.Item.Read<TransitionLog>();
        if (!log.IsOk) return Outcome<CommandResult>.Fail(log.Violation!);
        c.Inputs.TryGetValue("reset-on", out var reset);
        return Done(test(log.Value!.Entered(Text(state), States(reset)), limit));
    }

    // True when the item last came from `state`. Input: state.
    private static Outcome<CommandResult> Origin(CommandContext c)
    {
        if (!c.Inputs.TryGetValue("state", out var state) || state is null) return Missing("state");
        var log = c.Item.Read<TransitionLog>();
        if (!log.IsOk) return Outcome<CommandResult>.Fail(log.Violation!);
        return Done(log.Value!.Origin() == Text(state));
    }

    // Moves the item back to the state it last came from, or to the pending `return-to` state.
    private static Outcome<CommandResult> GoBack(CommandContext c)
    {
        if (c.Item.Fields.GetValueOrDefault(ReturnTo) is string { Length: > 0 } resume)
        {
            c.Writes.Add(new SetState(resume));
            c.Writes.Add(new SetField(ReturnTo, null));
            return new Outcome<CommandResult>.Ok(new CommandResult(null));
        }
        var log = c.Item.Read<TransitionLog>();
        if (!log.IsOk) return Outcome<CommandResult>.Fail(log.Violation!);
        if (log.Value!.Origin() is not { } origin)
            return Outcome<CommandResult>.Fail("no-origin", $"Item '{c.Item.Id}' has no recorded origin.");
        c.Writes.Add(new SetState(origin));
        return new Outcome<CommandResult>.Ok(new CommandResult(null));
    }

    private static string[] States(object? value) => value switch
    {
        null => [],
        string s => [s],
        IEnumerable list => [.. list.Cast<object?>().Select(Text)],
        _ => [Text(value)],
    };

    private static string Text(object? o) => Convert.ToString(o, CultureInfo.InvariantCulture) ?? "";

    private static Outcome<CommandResult> Done(bool b) => new Outcome<CommandResult>.Ok(new CommandResult(b));

    private static Outcome<CommandResult> Missing(string name) => Outcome<CommandResult>.Fail("missing-input", $"Missing input '{name}'.");
}
