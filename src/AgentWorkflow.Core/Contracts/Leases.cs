namespace AgentWorkflow.Core.Contracts;

// FROZEN CONTRACT.

// The only source of "now" for lease commands. Real impl = SystemClock; tests supply their own.
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

// Lease and assignment live in ordinary item fields so any store persists them. Expiry is ISO-8601 UTC ("o" format) text.
// Clearing a field = SetField(name, null). Lease commands (Commands/LeaseCommands.cs, an ICommandSource taking IClock):
//   lease-take(claimed-by, duration)  Writes  sets claimed-by, lease-expires = now + duration ("30m", "1h", "90s", "500ms")
//   lease-release()              Writes  clears claimed-by and lease-expires
//   lease-free(actor)            Reads   bool: no lease, OR expired, OR claimed by `actor` (an expired own lease still passes)
//   lease-expired()              Reads   bool: a lease exists and its expiry <= now
//   lease-claimed-by(actor)     Reads   bool: claimed-by == actor and not expired
//   assign(assignee)             Writes  sets the assignee pin; blank assignee clears it (a claim never sets the pin)
//   unassign()                   Writes  clears the assignee pin
//   assigned-to(actor)           Reads   bool: assignee == actor, or assignee unset
// Violations: missing-input, invalid-duration, malformed-lease (an expires field that is not parseable: treated as the lease being absent by Reads commands, which return a Violation instead).
public static class LeaseFields
{
    public const string ClaimedBy = "claimed-by";
    public const string Expires = "lease-expires";
    public const string Assignee = "assignee";
}
