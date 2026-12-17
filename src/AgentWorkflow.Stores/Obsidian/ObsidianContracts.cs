using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Stores.Obsidian;

// FROZEN CONTRACT. Obsidian CLI store (ObsidianStore).
//
// Transport: `obsidian eval code=<js>` (Obsidian >= 1.12.7, desktop app running). Observed on a live vault:
//   success   stdout "=> <value>"      a string result prints raw (no quotes); other values print as JS toString
//   failure   stdout "Error: <message>" for a throw or a rejected promise (e.g. "Error: File already exists.")
//   exit code is 0 in both cases; a script that returns undefined prints nothing
//   promises are awaited; `app` (the Obsidian API) is in scope
// So the runner parses stdout only, and empty output is a failure, never success.
//
// Every script returns JSON.stringify of an envelope: {"ok":true,"v":<value>} or {"err":"<code>","msg":"<text>"}.
// Codes the scripts emit map 1:1 to Violation codes: stale-token, item-exists, unknown-item, plan-contended.
// All caller data (ids, values, tokens) is embedded as JSON literals, never concatenated into script text.
//
// Item <-> note: <Folder>/<id>.md. YAML frontmatter holds `state` plus the item's fields; the body is never touched
// (Apply and Restore preserve it). A field named `state` is refused (`reserved-field`). Decode accepts any valid YAML
// (a human may edit properties in Obsidian, which rewrites the block); encode uses YamlDotNet.
//
// Token: cyrb53 hash of the full note text, computed in JS (a safe integer, so it round-trips as long). C# never hashes.
// Atomicity: a write is `vault.process(file, d => hash(d) === expected ? newText : d)`. Read, compare and write run in the app's
// single JS thread, so no window exists between check and write. C# computes newText from a prior read (optimistic), JS only swaps.
// Exclusive create is `vault.create` (throws on an existing path => item-exists).
// Delete and Restore use the same compare-in-callback pattern. A delete of a missing file prints nothing in Obsidian, so scripts
// check existence themselves and always return an envelope.
// Leases (IItemLeaser) live in a Map on globalThis inside the app: atomic, invisible to users, no files. Lost on app reload,
// which is harmless for short-ttl leases. C# passes `now` (TimeProvider) so tests control the clock.
// Find: pages of at most ListBatchSize notes under Folder, ordered by path, each page one script returning {id, text, token} per note
// plus the cursor (last path) for the next page; C# decodes (a corrupt note is skipped, as in FileStateStore). Paging exists because
// `obsidian eval` prints nothing when an async script runs past about a second, so one script cannot read hundreds of notes.
// Tokens: one script reads the notes for a set of ids in parallel and returns {id: token}; ObsidianCli halves the set and retries
// when the eval prints nothing (read-only, so safe).
// A failed page fails the whole listing; ObsidianStore.Find then throws ItemIndexUnavailableException rather than return a partial list.
// A filtered Find pages over the notes app.metadataCache cannot rule out (ObsidianScripts.Find), so text is read for likely matches only.
// TimeoutSeconds bounds one eval process (ObsidianCliRunner).
// ScriptDir holds the loader file of a long script (ObsidianCliRunner); null = ObsidianStoreModule.DefaultScriptDir.
// Envelopes are pure ASCII (ObsidianScripts prelude), so a read does not depend on the code page the CLI output is decoded with.
// Command must resolve on PATH to the Obsidian console CLI (Windows: Obsidian.com), not the GUI Obsidian.exe (ObsidianCommandResolver).
public sealed record ObsidianStoreOptions(
    string Folder = ObsidianStoreModule.DefaultFolder,
    string Command = ObsidianStoreModule.DefaultCommand,
    string? Vault = null,
    int ListBatchSize = ObsidianStoreModule.DefaultListBatchSize,
    int TimeoutSeconds = ObsidianStoreModule.DefaultTimeoutSeconds,
    string? TraceEvalDir = null,
    string? ScriptDir = null);

public interface IObsidianRunner
{
    // Ok(value) = the text after "=> ". Violations:
    //   obsidian-error         stdout was "Error: <message>" (message kept)
    //   obsidian-no-output     empty stdout
    //   obsidian-unavailable   process could not start, or ran past ObsidianStoreOptions.TimeoutSeconds
    Task<Outcome<string>> Eval(string code, CancellationToken ct = default);
}
