# Claude Code client samples

Per-role wiring for the sample pipeline (`samples/kanban.basic.workflow.yaml`).
Read `docs/user-guide.md` first (settings, thumbprint, build steps).

## 🚀 Install as a plugin (Recommended)

No file copying, no manual JSON edits. Two ways to point Claude Code
at the plugin — pick one:

- **You have this repo cloned** → `--plugin-dir`, step 1 below.
- **You don't** (e.g. a teammate you gave repo access to, not a public
  install) → marketplace add, no clone needed:

```sh
claude plugin marketplace add Neurosion/AgentWorkflow
claude plugin install agentworkflow@agentworkflow
```

Requires your existing git access to this repo (SSH key or `gh auth
login`/stored HTTPS credentials) — it's a private repo, this pulls
over your own credentials, nothing is published anywhere public.

```mermaid
flowchart LR
    A["🏁 claude --plugin-dir .../plugin"] --> B["💬 ask: set up AgentWorkflow"]
    B --> C["🔍 skill auto-finds API key + cert thumbprint"]
    C --> D{"❓ anything missing?"}
    D -- yes --> E["🙋 skill asks you"]
    D -- no --> F["📝 writes .env"]
    E --> F
    F --> G["📊 shows workflow diagram to confirm"]
    G --> H["✅ ready"]
```

**Step 1** — run this from inside the repo you want AgentWorkflow in
(swap in the real path to this repo; run it every session, it's not a
permanent install, nothing gets copied). The plugin's `.mcp.json` needs
`AGENT_ROLE`/`AGENT_ACTOR` set *before* `claude` starts — it reads them
from the launching shell, not from inside the session:

```sh
# POSIX
AGENT_ROLE=dev AGENT_ACTOR=dev-1 claude --plugin-dir /abs/path/to/AgentWorkflow/samples/claude-code/plugin
```

```powershell
# PowerShell
$env:AGENT_ROLE = "dev"; $env:AGENT_ACTOR = "dev-1"
claude --plugin-dir /abs/path/to/AgentWorkflow/samples/claude-code/plugin
```

One role per session this way (`business-analyst`, `architect`, `qa`,
`dev`, `code-reviewer`, `security-reviewer`, or `human`). Need several
roles running concurrently as subagents in one session instead? See
**Multi-role** in the setup skill (step 2 below) — swaps in
`mcp.roles.json`, which has one fixed-role server per persona and skips
this env-var step entirely.

**Step 2** — once the session starts, just say: **"set up AgentWorkflow."**

That runs the `setup-agentworkflow` skill. It will:

| Step | What it does |
|---|---|
| 🔍 Discover | Finds your Obsidian API key + cert thumbprint on its own, if it can |
| 🙋 Ask | Only asks you for what it *couldn't* find (vault location, workflow file) |
| 🔐 Write | Saves everything to `.env` — never printed in chat, never written anywhere else |
| 📊 Confirm | Shows you the live workflow diagram so you can check it's the right one before finishing |

⚠️ **Not included yet in the plugin:** the file-scope edit guard (the
`PreToolUse` hook from the manual `settings.json` below). Until that's
added, also do step 5 in **Install manually** below if you want edits
blocked outside the claimed item's file scope.

## Install manually (per project)

1. `dotnet build src/AgentWorkflow.Mcp -c Release`.
2. Copy `.env.example` → `.env` (repo-root `.gitignore` already covers
   `.env`), fill in the real values (`OBSIDIAN_TOKEN`,
   `OBSIDIAN_CERT_THUMBPRINT`, `WORKFLOW_PATH`, ...). Both `.mcp.json`
   shapes below reference these as `${VAR}` — one place to edit, no
   per-role duplication. Load it into the shell before launching
   `claude` (Claude Code expands `${VAR}` in `.mcp.json` `args`/`env`
   at session start, from whatever launched the process — it does not
   read `.env` itself):
   ```
   # PowerShell
   Get-Content .env | ForEach-Object { if ($_ -match '^([^#=]+)=(.*)$') { Set-Item "env:$($matches[1])" $matches[2] } }
   # POSIX
   set -a; source .env; set +a
   ```
3. Copy an `.mcp.json` into the project — two shapes, pick one:
   - `mcp.json` — **one** entry (`workflow`), additionally parameterized
     by `${AGENT_ROLE}`/`${AGENT_ACTOR}`:
     ```
     AGENT_ROLE=dev AGENT_ACTOR=dev-1 claude
     ```
     One role per session — a fresh `claude` launch per role, same file.
   - `mcp.roles.json` — **one entry per role** (`workflow-dev`,
     `workflow-architect`, ...), all connectable at once. Copy this
     instead when you want every role's tools visible in one session and
     will rely on the caller (a subagent's own prompt, or a human) to
     only call its assigned role's tool names — this does **not**
     enforce role isolation by itself; the file-scope `PreToolUse` hook
     still guards edits regardless of which entry's tools got called.
4. Optional, VS Code integrated terminal only: copy
   `vscode.settings.json` → project's `.vscode/settings.json` (merge if
   one exists), fill in real values. **`.vscode/settings.json` is not
   gitignored by default** — check your project's `.gitignore` before
   committing it, or keep the filled copy untracked
   (`git update-index --skip-worktree` or a local ignore rule), same
   concern as `.env`. This makes every new integrated terminal in the
   workspace inherit the vars automatically — skip the manual
   `Get-Content .env | ...` / `source .env` step from step 2. A
   `claude` launched outside VS Code's integrated terminal (plain
   shell, CI) still needs `.env` sourced manually.
5. Copy `settings.json` → project's `.claude/settings.json` (or merge);
   replace `/abs/path/to/vault` with the real vault root.
   The `PreToolUse` hook (Write|Edit|MultiEdit) runs `hook pre-tool-use
   --role "$AGENT_ROLE" --actor "$AGENT_ACTOR"` — shell-form command
   string, so it expands the same launch-time env vars as `.mcp.json`
   (`.claude/settings.json` hook `args` themselves do **not** support
   `${VAR}` expansion; only a shell-form `command` string does). Exit 2
   blocks any edit outside the actor's claimed item's file scope (fail
   closed); keep `timeout` above `Hook__Timeout` (10s).
6. Tool surface served is derived from `AGENT_ROLE` at connect time
   (list per role: `docs/user-guide.md#roles-and-tools`).

Known limit: running several roles as one session's *subagents* (not
separate `claude` sessions) isn't verified safe yet — use a separate
session per role for now.
