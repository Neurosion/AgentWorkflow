# Claude Code client samples

Per-role wiring for the sample pipeline (`samples/kanban.workflow.yaml`).
Read `docs/user-guide.md` first (settings, thumbprint, build steps).

## Install (per project)

1. `dotnet build src/AgentWorkflow.Mcp -c Release`.
2. Copy an `.mcp.json` into the project — two shapes, pick one:
   - `mcp.json` — **one** entry (`workflow`), parameterized by
     `${AGENT_ROLE}`/`${AGENT_ACTOR}`, set in the shell before launching
     `claude` (Claude Code expands `${VAR}` in `.mcp.json` `args`/`env`
     at session start):
     ```
     AGENT_ROLE=dev AGENT_ACTOR=dev-1 claude
     ```
     One role per session — a fresh `claude` launch per role, same file.
   - `mcp.roles.json` — **one entry per role** (`workflow-dev`,
     `workflow-architect`, ...), all connectable at once, no env vars to
     set. Copy this instead when you want every role's tools visible in
     one session and will rely on the caller (a subagent's own prompt,
     or a human) to only call its assigned role's tool names — this
     does **not** enforce role isolation by itself (see F-10 below); the
     file-scope `PreToolUse` hook still guards edits regardless of which
     entry's tools got called.
   Either shape: replace every `/abs/...` path (dll, `Workflow__Path`)
   and `<sha256-hex>` thumbprint; set `OBSIDIAN_TOKEN` in the
   environment (never in the file).
3. Copy `settings.json` → project's `.claude/settings.json` (or merge);
   replace `/abs/path/to/vault` with the real vault root.
   The `PreToolUse` hook (Write|Edit|MultiEdit) runs `hook pre-tool-use
   --role "$AGENT_ROLE" --actor "$AGENT_ACTOR"` — shell-form command
   string, so it expands the same launch-time env vars as `.mcp.json`
   (`.claude/settings.json` hook `args` themselves do **not** support
   `${VAR}` expansion; only a shell-form `command` string does). Exit 2
   blocks any edit outside the actor's claimed item's file scope (fail
   closed); keep `timeout` above `Hook__Timeout` (10s).
4. Tool surface served is derived from `AGENT_ROLE` at connect time
   (list per role: `docs/user-guide.md#roles-and-tools`).

## Per-role subagent scoping — F-10 unverified

Whether a single Claude Code session's *subagents* can each carry a
different `AGENT_ROLE`/`AGENT_ACTOR` (one subagent acting `dev`, another
`code-reviewer`, inside one parent session) is **unverified** — the MCP
server and hook both bind to whatever env the parent session's `claude`
process launched with, once, at session start.

**Fallback (use this until F-10 resolves):** run one Claude Code session
per role, each launched with its own `AGENT_ROLE`/`AGENT_ACTOR` env pair
against the same `.mcp.json`. Do not rely on subagent-level env overrides
to keep a business-analyst subagent off `dev`-role tools inside a shared
session.

## F-9 live checks (run first, before trusting writes)

Run against a real Obsidian vault + Local REST API plugin before
depending on any of this:

- Vault reachable at `Obsidian__BaseAddress` over https (loopback http
  only), API key accepted.
- Certificate thumbprint check: confirm a wrong/unset
  `Obsidian__CertificateThumbprint` behaves as documented (unset = normal
  chain validation).
- Confirm no `PUT /vault/` call is ever made by the server — writes are
  token-checked `PATCH` only (project rule; verify against real traffic,
  not just code review).
- Confirm `--role`/`--actor` validation: an unknown role, or `rollup`,
  fails startup (exit 1, stderr, nothing served).
- Writer behavior on the live plugin (F-9): whether PATCH returns the
  new `version`; `replace` with object, list and `null` values; heading
  targets as the full path incl. the H1; `createTargetIfMissing` puts a
  new heading at `##` under the H1; newlines in heading `replace`;
  MOVE create-if-absent (409, rename-onto-existing); `DELETE
  ?permanent=true`; `_agentworkflow/tmp` is indexed. Use a scratch vault.
- Confirm the deny rules in `settings.json` actually block a Write/Edit
  attempt at the vault path in your Claude Code build — deny-rule syntax
  across Claude Code versions isn't guaranteed stable; re-check after any
  Claude Code upgrade. **Verified 2026-09-27:** only `Edit(path)` rules are
  matched by file permission checks; `Write(path)`/`MultiEdit(path)` deny
  rules are silently dead (current build warns and ignores them — every
  file-editing tool is covered by the single `Edit` rule). `settings.json`
  here carries `Edit(...)` only. Confirmed the surviving rule blocks under
  `--permission-mode default`; headless `-p` with no explicit mode may
  auto-approve edits without prompting — always pin `--permission-mode
  default` (or your intended mode) when running this sample non-interactively.

## Spawn-failure residual

The `hook pre-tool-use` verb is fail-closed for the cases
it runs in. If the hook process itself fails to spawn (missing binary,
OS-level exec failure), that is a harness-level residual outside the
hook's control — a manual review item, not something this sample or T13
automates around.
