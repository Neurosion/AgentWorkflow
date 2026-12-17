using System.Globalization;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// Lease and assignment commands over ordinary item fields; see Contracts/Leases.cs.
public sealed class LeaseCommands(IClock clock) : ICommandSource
{
    public IEnumerable<CommandSpec> Specs() =>
    [
        Writer("lease-take", Take),
        Writer("lease-release", _ => [new SetField(LeaseFields.ClaimedBy, null), new SetField(LeaseFields.Expires, null)]),
        Reader("lease-free", Free),
        Reader("lease-expired", c => WithLease(c, lease => lease is { } l && l.Expires <= clock.UtcNow, lease => lease is null ? "there is no lease to expire" : $"the lease runs until {lease.Expires:o}")),
        Reader("lease-claimed-by", ClaimedBy),
        Writer("assign", Assign),
        Writer("unassign", _ => [new SetField(LeaseFields.Assignee, null)]),
        Reader("assigned-to", AssignedTo),
    ];

    private sealed record Lease(string? ClaimedBy, DateTimeOffset Expires);

    private Outcome<WriteOp[]> Take(CommandContext c)
    {
        var claimedBy = Text(c, "claimed-by");
        if (claimedBy is null) return Missing<WriteOp[]>("claimed-by");
        var duration = Text(c, "duration");
        if (duration is null) return Missing<WriteOp[]>("duration");
        var span = ParseDuration(duration);
        if (span is null)
            return Outcome<WriteOp[]>.Fail("invalid-duration", $"Invalid duration '{duration}'; use a positive number with s, m, h or ms.");
        var expires = (clock.UtcNow + span.Value).ToString("o", CultureInfo.InvariantCulture);
        return new Outcome<WriteOp[]>.Ok([new SetField(LeaseFields.ClaimedBy, claimedBy), new SetField(LeaseFields.Expires, expires)]);
    }

    private static Outcome<WriteOp[]> Assign(CommandContext c)
    {
        if (!c.Inputs.ContainsKey("assignee")) return Missing<WriteOp[]>("assignee");
        var assignee = Text(c, "assignee");
        return new Outcome<WriteOp[]>.Ok([new SetField(LeaseFields.Assignee, string.IsNullOrWhiteSpace(assignee) ? null : assignee)]);
    }

    private Outcome<CommandResult> Free(CommandContext c)
    {
        var actor = Text(c, "actor");
        if (actor is null) return Missing<CommandResult>("actor");
        return WithLease(c, lease => lease is null || lease.Expires <= clock.UtcNow || lease.ClaimedBy == actor, lease => $"held by {lease?.ClaimedBy} until {lease?.Expires:o}");
    }

    private Outcome<CommandResult> ClaimedBy(CommandContext c)
    {
        var actor = Text(c, "actor");
        if (actor is null) return Missing<CommandResult>("actor");
        return WithLease(c, lease => lease is { } l && l.ClaimedBy == actor && l.Expires > clock.UtcNow, lease => lease is null
            ? $"nobody holds a lease; expected {actor}"
            : lease.Expires <= clock.UtcNow ? $"{lease.ClaimedBy}'s lease expired at {lease.Expires:o}" : $"held by {lease.ClaimedBy}, expected {actor}");
    }

    private static Outcome<CommandResult> AssignedTo(CommandContext c)
    {
        var actor = Text(c, "actor");
        if (actor is null) return Missing<CommandResult>("actor");
        var assignee = Field(c, LeaseFields.Assignee);
        return string.IsNullOrWhiteSpace(assignee) || assignee == actor ? Done(true) : Done(false, $"assigned to {assignee}, not {actor}");
    }

    // Lease is absent when the expires field is unset; an unparseable expires is a violation.
    private static Outcome<CommandResult> WithLease(CommandContext c, Func<Lease?, bool> test, Func<Lease?, string> why)
    {
        var raw = Field(c, LeaseFields.Expires);
        if (string.IsNullOrWhiteSpace(raw)) return Done(test(null), why(null));
        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expires))
            return Outcome<CommandResult>.Fail("malformed-lease", $"Field '{LeaseFields.Expires}' is not a valid ISO-8601 time: '{raw}'.");
        var lease = new Lease(Field(c, LeaseFields.ClaimedBy), expires);
        return Done(test(lease), why(lease));
    }

    // s | m | h | ms suffix, positive integer.
    internal static TimeSpan? ParseDuration(string text)
    {
        text = text.Trim();
        var (suffix, unit) = text switch
        {
            _ when text.EndsWith("ms", StringComparison.Ordinal) => ("ms", TimeSpan.FromMilliseconds(1)),
            _ when text.EndsWith('s') => ("s", TimeSpan.FromSeconds(1)),
            _ when text.EndsWith('m') => ("m", TimeSpan.FromMinutes(1)),
            _ when text.EndsWith('h') => ("h", TimeSpan.FromHours(1)),
            _ => ("", TimeSpan.Zero),
        };
        if (suffix.Length == 0) return null;
        var digits = text[..^suffix.Length];
        return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 && n <= int.MaxValue
            ? unit * n
            : null;
    }

    private static string? Field(CommandContext c, string name) =>
        c.Item.Fields.TryGetValue(name, out var v) ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;

    private static string? Text(CommandContext c, string name) =>
        c.Inputs.TryGetValue(name, out var v) && v is not null ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;

    private static Outcome<CommandResult> Done(bool b, string? why = null) => new Outcome<CommandResult>.Ok(new CommandResult(b, b ? null : why));

    private static Outcome<T> Missing<T>(string name) => Outcome<T>.Fail("missing-input", $"Missing input '{name}'.");

    private static CommandSpec Reader(string name, Func<CommandContext, Outcome<CommandResult>> run) =>
        new(name, Effect.Reads, null, (c, _) => Task.FromResult(run(c)));

    private static CommandSpec Writer(string name, Func<CommandContext, Outcome<WriteOp[]>> build) =>
        new(name, Effect.Writes, null, (c, _) => Task.FromResult(Apply(c, build(c))));

    private static CommandSpec Writer(string name, Func<CommandContext, WriteOp[]> build) =>
        Writer(name, c => new Outcome<WriteOp[]>.Ok(build(c)));

    private static Outcome<CommandResult> Apply(CommandContext c, Outcome<WriteOp[]> ops)
    {
        if (!ops.IsOk) return Outcome<CommandResult>.Fail(ops.Violation!);
        foreach (var op in ops.Value!) c.Writes.Add(op);
        return new Outcome<CommandResult>.Ok(new CommandResult(null));
    }
}
