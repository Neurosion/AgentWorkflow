namespace AgentWorkflow.Core.Contracts;

// FROZEN CONTRACT. Plan, validate, execute.
//
// Planner: plays the event cascade against an overlay (reads = store, writes = in-memory) and returns one concrete Plan.
// Consumers never see Plan; each takes only the narrow views it needs (generic constraints give the intersection).
//
//   IPlanSteps    redo: per-item merged ops (last write wins), base token, apply order
//   IUndoable     pre-images for rollback
//   IReadSet      every item read while planning, with the token seen (verified before any write)
//   IValidated    findings from validators run against the overlay post-state
//   IHasEffects   post-commit `after` calls (their outputs are unknown at plan time)
//
// Execution (all-or-nothing cascade: a planning veto means nothing was written):
//   1. Verify IReadSet and every step's BaseToken against the store. Any mismatch => Violation `plan-stale`, nothing written.
//   2. Write the plan log (IPlanLog.Begin) before the first write; it is the roll-forward source.
//   3. Apply steps in order. A transient failure retries up to ExecutorOptions.MaxAttempts, then triggers rollback.
//      A stale token is not transient: it goes straight to rollback.
//   4. Each applied step records its post-apply token in the log.
//   5. Rollback (RollbackExecutor) restores in reverse order, only where the item's current token equals the logged post token.
//      Created items are removed only through IItemDeleter. A mismatch, or a store without IItemDeleter/IItemRestorer, is a
//      warning in ExecResult.Warnings; everything else is still rolled back. The log stays, marked `unresolved`, if anything remains.
//
// Capabilities are separate store interfaces detected by pattern match at the composition root (never inside an executor).
// A wrapper store must forward every capability its inner store has.
public sealed record PlannedStep(string ItemId, long BaseToken, IReadOnlyList<WriteOp> Ops);

public sealed record PreImage(string ItemId, ItemSnapshot? Before);

public sealed record ReadEntry(string ItemId, long Token);

public enum Severity
{
    Warning,
    Error,
}

public sealed record Finding(Violation Violation, Severity Severity);

public sealed record PlannedAfter(string Action, string ItemId, string Actor, CommandCall Call, IReadOnlyDictionary<string, object?> Bag);

public interface IPlanIdentity
{
    // Stable id of this plan run; keys the plan log so a decorator can find the log of a failed inner execution.
    string PlanId { get; }
}

public interface IPlanSteps
{
    IReadOnlyList<PlannedStep> Steps { get; }
}

public interface IUndoable
{
    IReadOnlyList<PreImage> PreImages { get; }
}

public interface IReadSet
{
    IReadOnlyList<ReadEntry> Reads { get; }
}

public interface IValidated
{
    IReadOnlyList<Finding> Findings { get; }
}

public interface IHasEffects
{
    IReadOnlyList<PlannedAfter> Effects { get; }
}

public sealed record Plan(
    string PlanId,
    IReadOnlyList<PlannedStep> Steps,
    IReadOnlyList<PreImage> PreImages,
    IReadOnlyList<ReadEntry> Reads,
    IReadOnlyList<Finding> Findings,
    IReadOnlyList<PlannedAfter> Effects,
    IReadOnlyList<string> Applied) : IPlanIdentity, IPlanSteps, IUndoable, IReadSet, IValidated, IHasEffects;

public interface IPlanner
{
    // Violation = the cascade was refused (no-action, role-denied, a Before veto, cascade-limit). Nothing was written.
    Task<Outcome<Plan>> Plan(Event @event, CancellationToken ct = default);
}

// FollowUps: events built from `fire` after-steps, for the caller to submit once the plan has committed.
public sealed record ExecResult(
    IReadOnlyList<string> Applied, IReadOnlyList<AfterFailure> AfterFailures, IReadOnlyList<string> Warnings, bool RolledBack,
    IReadOnlyList<Event>? FollowUps = null);

public interface IPlanExecutor<in TPlan>
{
    Task<Outcome<ExecResult>> Execute(TPlan plan, CancellationToken ct = default);
}

public sealed record ExecutorOptions(int MaxAttempts = 3, int MaxRollbackAttempts = 3);

// Store capabilities (progressive enhancement). Each is optional on a store.
// Dry check of one planned step: the Violation the store would give when it writes the step's ops for a content reason (text a note
// cannot hold), or null. Reads, never writes. The engine runs it for every step before the first write and in Preview, so a bad
// part fails with nothing created instead of after the children exist.
public interface IWriteValidator
{
    Task<Violation?> Check(PlannedStep step, CancellationToken ct = default);
}

public interface IItemDeleter
{
    // Token-checked. Stale token => Violation `stale-token`, nothing changed.
    Task<Outcome<bool>> Delete(string itemId, long expectedToken, CancellationToken ct = default);
}

// Numbers that are never handed out twice. Next(key, floor) = max(the key's counter, floor) + 1, stored before it returns, so a
// number stays spent after its item is deleted. `floor` lets a store whose items predate the counter (or were seeded by hand)
// start above them. Keys are safe path segments (ItemIds.IsSafe). Counters live beside the items and never show up in Find.
// Release(key, n) gives back a number whose create was rolled back: when n is still the key's counter it moves back to n - 1 and the
// result is true; when a later Next has moved past n (another create took the next number) nothing changes, n stays spent, false.
public interface IIdCounter
{
    Task<Outcome<long>> Next(string key, long floor, CancellationToken ct = default);

    Task<Outcome<bool>> Release(string key, long number, CancellationToken ct = default);
}

public interface IItemRestorer
{
    // Token-checked whole-item restore: state and fields become those of `image`. Stale token => Violation `stale-token`.
    Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default);
}

// Current tokens of many items in as few store calls as the store can manage; the executor verifies a plan's read set with one call.
// An id the store has no readable item for is absent from the result (what Get would answer null for). A store that cannot read
// throws ItemIndexUnavailableException, as Find does; so does a read error on any one id. Without this capability the executor falls back to PerItemTokens (one Fetch per id).
public interface IItemTokenReader
{
    Task<IReadOnlyDictionary<string, long>> Tokens(IReadOnlyCollection<string> itemIds, CancellationToken ct = default);
}

// Write-ahead log for one plan run. Implementations persist durably (FilePlanLog: one JSON file per run; a closed log is deleted at once).
public enum LogStatus
{
    Open,
    Committed,
    RolledBack,
    Unresolved,
}

public sealed record LogApplied(string ItemId, long PostToken);

public interface IPlanLog
{
    // Persists the redo steps and pre-images before the first write.
    Task<Outcome<bool>> Begin(string planId, IPlanSteps steps, IUndoable undo, IHasEffects effects, CancellationToken ct = default);

    Task<Outcome<bool>> Applied(string planId, LogApplied entry, CancellationToken ct = default);

    Task<Outcome<IReadOnlyList<LogApplied>>> AppliedSoFar(string planId, CancellationToken ct = default);

    Task<Outcome<bool>> Close(string planId, LogStatus status, CancellationToken ct = default);

    // Plans whose log is still Open (a crash or an exhausted retry left them): the resume worklist.
    Task<Outcome<IReadOnlyList<string>>> OpenPlanIds(CancellationToken ct = default);

    // null = no such log.
    Task<Outcome<PlanLogRecord?>> Read(string planId, CancellationToken ct = default);
}

// A validator is a Reads command run against the overlay post-state once per item the plan changes (item = that item, in its
// post-plan state). It returns bool; false => Finding(Violation(Code, Message), Severity). A command Violation => Error finding with
// that violation. `States` null = every state. Validators never write.
public sealed record ValidatorDefinition(string Code, string Message, Severity Severity, CommandCall Call, IReadOnlyList<string>? States = null);

// Optional store capability: exclusive, expiring item leases that are opaque to store users. A lease is never visible through
// Get/Find/listing, never changes an item's token or fields, and an unreadable/corrupt lease counts as expired.
// Acquire: free or expired => handle; held unexpired by another owner => Violation `plan-contended`; same owner => renewed.
// Release is idempotent and best-effort (a lease that moved on or expired is ignored).
public sealed record LeaseHandle(string ItemId, string Owner, DateTimeOffset Until);

public interface IItemLeaser
{
    Task<Outcome<LeaseHandle>> Acquire(string itemId, string owner, TimeSpan ttl, CancellationToken ct = default);

    Task<Outcome<bool>> Release(LeaseHandle handle, CancellationToken ct = default);
}
