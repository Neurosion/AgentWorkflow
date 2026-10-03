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
permanent install, nothing gets copied):

```sh
claude --plugin-dir /abs/path/to/AgentWorkflow/samples/claude-code/plugin
```

**Step 2** — once the session starts, just say: **"set up AgentWorkflow."**

That runs the `setup-agentworkflow` skill. It will:

| Step | What it does |
|---|---|
| 🔍 Discover | Finds your Obsidian API key + cert thumbprint on its own, if it can |
| 🙋 Ask | Only asks you for what it *couldn't* find (vault location, workflow file, role, actor) |
| 🔐 Write | Saves connection settings to `.env` — never printed in chat, never written anywhere else |
| 🔑 Mint | Runs `dotnet dnx AgentWorkflow.Mcp --prerelease --yes -- mint-token --workflow default --role <role> --actor <actor>` and gives you the token |
| 📊 Confirm | Shows you the live workflow diagram so you can check it's the right one before finishing |

The server is one process serving whatever persona's token accompanies
each call — there is no per-role process or launch-time `--role`
anymore. **You must tell the agent, in its own instructions (a
`CLAUDE.md`, a system prompt, or the skill's own follow-up), to pass
its minted token as the `token` argument on every AgentWorkflow tool
call.** The token is HMAC-signed and unforgeable, but it does travel
as a normal, visible tool argument, not a hidden channel — nothing
enforces that the agent actually includes it besides those
instructions, so treat the persona-file-read guard (not built yet) and
these instructions as the only things narrowing what a given persona
can do.

## Install manually (per project)

1. `dotnet build src/AgentWorkflow.Mcp -c Release`.
2. Copy `.env.example` → `.env` (repo-root `.gitignore` already covers
   `.env`), fill in the real values (`OBSIDIAN_TOKEN`,
   `OBSIDIAN_CERT_THUMBPRINT`, `WORKFLOW_PATH`, `SESSION_TOKEN_SECRET`,
   ...). `.mcp.json` references these as `${VAR}` — one place to edit.
   Load it into the shell before launching `claude` (Claude Code
   expands `${VAR}` in `.mcp.json` `args`/`env` at session start, from
   whatever launched the process — it does not read `.env` itself):
   ```
   # PowerShell
   Get-Content .env | ForEach-Object { if ($_ -match '^([^#=]+)=(.*)$') { Set-Item "env:$($matches[1])" $matches[2] } }
   # POSIX
   set -a; source .env; set +a
   ```
3. Copy `mcp.json` into the project. One server entry (`workflow`), no
   `--role`/`--actor` args: the process serves whoever's token rides
   with the call.
4. Mint one token per persona you'll use in this session (needs `Session__TokenSecret` set in the shell, the same value the server uses):
   ```sh
   dotnet dnx AgentWorkflow.Mcp --prerelease --yes -- mint-token --workflow default --role dev --actor dev-1
   ```
   Tell the agent (its own instructions, not this repo's) to send that
   token as the `token` argument on every AgentWorkflow tool call.
5. Optional, VS Code integrated terminal only: copy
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
6. Copy `settings.json` → project's `.claude/settings.json` (or merge);
   replace `/abs/path/to/vault` with the real vault root.
   The `PreToolUse` hook (Write|Edit|MultiEdit) runs `hook pre-tool-use
   --role "$AGENT_ROLE" --actor "$AGENT_ACTOR"` — a separate,
   CLI-arg-identified path from the MCP server itself (no token
   involved), still launched per edit from the shell's env vars. Exit 2
   blocks any edit outside the actor's claimed item's file scope (fail
   closed); keep `timeout` above `Hook__Timeout` (10s).
   The `PostToolUse` hook (Bash) runs `hook post-tool-use`: the third
   identical command in a session exits 2, nudging the agent to script it
   or add it to the command catalog. Advisory; fails open.
7. Tool surface served is derived from the token's role at call time
   (list per role: `docs/user-guide.md#roles-and-tools`).
