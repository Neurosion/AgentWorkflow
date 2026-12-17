# Claude Code client samples

Claude Code only. Other AI tools: `setup --client cursor|vscode|generic` ([getting started](../../docs/getting-started.md)).

Per-role wiring for the sample pipeline (`samples/default.workflow.yaml`).
Read `docs/user-guide.md` first (setup steps; settings in `docs/configuration.md`).

## 🚀 Install as a plugin (Recommended)

No file copying, no manual JSON edits. Two ways to point Claude Code
at the plugin — pick one:

- **You have this repo cloned** → `--plugin-dir`, step 1 below.
- **You don't** → marketplace add, no clone needed:

```sh
claude plugin marketplace add Neurosion/AgentWorkflow
claude plugin install agentworkflow@agentworkflow
```

```mermaid
flowchart LR
    A["🏁 claude --plugin-dir .../plugin"] --> B["💬 ask: set up AgentWorkflow"]
    B --> C["🔍 skill auto-finds API key"]
    C --> D{"❓ anything missing?"}
    D -- yes --> E["🙋 skill asks you"]
    D -- no --> F["📝 runs setup"]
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
| 🔍 Discover | Picks the plain-file store (default); finds an Obsidian API key only if you choose Obsidian |
| 🙋 Ask | Only asks what it *couldn't* find (store choice, workflow file, role, actor) |
| 🔐 Write | Runs `setup --client claude`: settings and the paths of a generated ES256 key pair (kept in `~/.agentworkflow/keys/`, outside the project) go to `.agentworkflow/local.env`, never chat |
| 🔑 Mint | Runs `aw mint-token --env-file .agentworkflow/local.env --workflow default --role <role> --actor <actor>` and gives you the token |
| 📝 Brief | Installs the agent loop block to `.claude/agentworkflow.md`, `@`-imported from `CLAUDE.md`; `configure-role` adds each agent's token line |
| 📊 Confirm | Shows you the live workflow diagram so you can check it's the right one before finishing |

The server is one process serving whatever agent's token accompanies
each call. **Tell the agent, in its own instructions (a `CLAUDE.md`, a
system prompt, or the skill's own follow-up), to pass its minted token as
the `token` argument on every AgentWorkflow tool call.** The token is
ES256-signed, so the server rejects a forged or altered one, but it
travels as a normal, visible tool argument. An agent that holds a token
can use it, so hand each agent only its own.

## Install manually (per project)

1. `dotnet build src/AgentWorkflow.Mcp -c Release` (the server) and `dotnet build src/AgentWorkflow.Cli -c Release` (the `aw` command the hooks and token minting use).
2. Copy `.env.example` → `.env` (repo-root `.gitignore` already covers
   `.env`), fill in the real values (`STORE_ROOT`,
   `WORKFLOW_PATH`, `SESSION_PUBLIC_KEY_PATH`,
   ...). The default store is plain files (`STORE_KIND=file`); for Obsidian see
   `docs/configuration.md` (Work-item store). `.mcp.json` references these as `${VAR}` — one place to edit.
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
4. Mint one token per agent you'll use in this session (`--env-file .agentworkflow/local.env` locates the private key next to the public key; the server needs only the public key):
   ```sh
   aw mint-token --workflow default --role dev --actor dev-1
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
   replace `/abs/path/to/store` with the real store root (`STORE_ROOT`).
   The `PreToolUse` hook (Write|Edit|MultiEdit|NotebookEdit) runs `hook pre-tool-use
   --role "$AGENT_ROLE" --actor "$AGENT_ACTOR"` — a separate,
   CLI-arg-identified path from the MCP server itself (no token
   involved), still launched per edit from the shell's env vars. Exit 2
   blocks any edit outside the actor's claimed item's file scope; keep
   `timeout` above `Hook__Timeout` (10s). The hook entries run `aw` by
   name, so `aw` must be on the PATH (the release file is named
   `AgentWorkflow.Cli`: save or rename it `aw`, or install the tool with
   `dotnet tool install --global AgentWorkflow.Cli --prerelease`, which on
   Windows writes `aw.cmd`). The `PreToolUse` command looks for `aw`, then
   `aw.cmd`, and fails closed: if neither is found, or `aw` exits non-zero,
   it exits 2 with the reason and the edit is blocked. Copy the whole
   command. It needs bash on Windows (Git Bash). `aw setup` checks for `aw`
   and refuses to run without it.
   `aw setup` also installs this hook for a workflow with file scope; the hook
   reads `AGENT_ROLE` and `AGENT_ACTOR` from the agent's environment (`aw run`
   sets both; an agent started by hand needs both set before it starts).
   The `PostToolUse` hook (Bash) runs `hook post-tool-use`: the third
   identical command in a session exits 2, nudging the agent to script it
   or add it to the command catalog. Advisory; fails open.
7. Tool surface served is derived from the token's role at call time
   (list per role: `docs/tool-reference.md#who-gets-which-tool`).
