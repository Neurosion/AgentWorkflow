using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Stores.Obsidian;

// One note as the vault holds it. Token is the vault's hash of Text; a write succeeds only while the stored text still hashes to it.
public sealed record ObsidianNote(string Text, long Token);

public sealed record ObsidianNoteEntry(string Id, string Text, long Token);

// The frontmatter part of an ItemFilter a listing can check before reading note text: `state` in States (null = any), and each
// field equal to its string. A field held as `[[id]]` compares as `id`. Each Present key holds a value other than null or ''.
public sealed record ObsidianListFilter(
    IReadOnlyList<string>? States, IReadOnlyDictionary<string, string> Fields, IReadOnlyList<string>? Present = null);

// How ObsidianStore reaches a vault. The store owns note <-> item mapping; a transport owns the calls and their atomicity.
// ObsidianCli (obsidian eval over a runner) is one implementation. Every method reports failure as a Violation, never by throwing.
// Violation codes a transport must keep: unknown-item, item-exists, stale-token, plan-contended (see ObsidianContracts.cs).
public interface IObsidianTransport
{
    // The note at `path`. `id` only names the item in an unknown-item violation.
    Task<Outcome<ObsidianNote>> Read(string path, string id, CancellationToken ct);

    // Token of each note <folder>/<id>.md, keyed by id; a missing or empty (tombstone) note is left out. As few calls as the script
    // size and eval time window allow; any failed call fails the whole read.
    Task<Outcome<IReadOnlyDictionary<string, long>>> Tokens(string folder, IReadOnlyList<string> ids, CancellationToken ct);

    // Every note directly under `folder`. A note whose read fails mid-listing is left out; a call that fails fails the whole listing.
    // `filter` (null = none) lets the transport leave out notes that cannot match it; it may return more, never fewer.
    Task<Outcome<IReadOnlyList<ObsidianNoteEntry>>> List(string folder, ObsidianListFilter? filter, CancellationToken ct);

    // Exclusive create (the folder is created if missing). An existing note is item-exists, except an empty tombstone left
    // by a delete that never finished, which is taken over. Returns the new token.
    Task<Outcome<long>> Create(string folder, string path, string id, string text, CancellationToken ct);

    // Replace the note's text only if it still hashes to `expectedToken`, else stale-token. Returns the new token.
    Task<Outcome<long>> Write(string path, string id, long expectedToken, string text, CancellationToken ct);

    // Remove the note only if it still hashes to `expectedToken`, else stale-token.
    Task<Outcome<bool>> Delete(string path, string id, long expectedToken, CancellationToken ct);

    // Advances the counter note at `path` to max(its number, floor) + 1 and returns that number; the note and its folder are created
    // if missing. Atomic in the app, like Write.
    Task<Outcome<long>> Bump(string path, long floor, CancellationToken ct);

    // Moves the counter note at `path` back from `number` to number - 1 when it still holds `number`; true when it moved. Atomic in the app.
    Task<Outcome<bool>> Unbump(string path, long number, CancellationToken ct);

    // Lease keyed by `key`, held until the returned unix-ms instant; plan-contended while another owner holds it.
    Task<Outcome<long>> Acquire(string key, string owner, long nowMs, long ttlMs, CancellationToken ct);

    // True when the lease matched owner and expiry and was released.
    Task<Outcome<bool>> Release(string key, string owner, long untilMs, CancellationToken ct);
}
