---
name: setup-agentworkflow
description: Guided setup of the AgentWorkflow MCP server in this repo — discovers what it can, asks for the rest, writes .env and copies the client config samples.
---

# Setup AgentWorkflow MCP

Goal: a working `.env`, `.mcp.json`, `.claude/settings.json`, and one
minted identity token per persona in this repo, with as little manual
entry as possible. Values needed: `OBSIDIAN_BASE_ADDRESS`,
`OBSIDIAN_TOKEN`, `OBSIDIAN_CERT_THUMBPRINT`, `OBSIDIAN_NOTES_FOLDER`,
`WORKFLOW_PATH`, `SESSION_TOKEN_SECRET` (a shared HMAC secret the skill
can generate if the user has none yet).

Run these steps in order. Each is best-effort discovery, falling
through to AskUserQuestion only for what can't be found or verified.

## 1. Locate the AgentWorkflow repo

Ask the user for the AgentWorkflow repo path if not already known from
context (needed for `WORKFLOW_PATH` and to find `samples/claude-code/`
to copy from). Do not guess a path.

## 2. Locate the Obsidian vault

Ask the user for the vault root if not already known from context or a
prior `.mcp.json` in this repo. Do not scan the filesystem for vaults
unprompted — that's broader access than this task needs.

## 3. Discover the API key and base address

Local REST API plugin stores its config at
`<vault>/.obsidian/plugins/obsidian-local-rest-api/data.json`
(standard Obsidian plugin storage — not verified against this specific
plugin version, confirm the key name matches once read). Read it if
present:
- `apiKey` (or similarly named field) → `OBSIDIAN_TOKEN`.
- Look for an HTTPS port field; default is `27124` →
  `OBSIDIAN_BASE_ADDRESS=https://127.0.0.1:27124/`.

If the file is missing, unreadable, or the key field isn't obviously
there: ask the user for the API key via AskUserQuestion rather than
guessing a field name. Never invent a key.

## 4. Discover the certificate thumbprint

Only needed if `OBSIDIAN_BASE_ADDRESS` is `https`. Probe the live TLS
handshake and compute the SHA-256 of the leaf cert, e.g.:

```sh
openssl s_client -connect 127.0.0.1:27124 -servername 127.0.0.1 </dev/null 2>/dev/null \
  | openssl x509 -noout -fingerprint -sha256 \
  | sed 's/.*=//;s/://g'
```

(PowerShell equivalent: open the socket with
`System.Net.Security.SslStream`, read `RemoteCertificate`, hash it —
use if `openssl` isn't on PATH.)

If the plugin isn't running yet, or the probe fails: tell the user to
start Obsidian + the plugin first, don't fall back to an unset
thumbprint silently — confirm with the user whether they want to skip
pinning (loopback `http` instead) or start the plugin and retry.

## 5. Notes folder and workflow file

- `OBSIDIAN_NOTES_FOLDER`: ask the user (vault-relative folder for work
  item notes; empty string = vault root — valid, not an error).
- `WORKFLOW_PATH`: ask the user which sample
  (`kanban.basic.workflow.yaml` / `kanban.advanced.workflow.yaml`) or a
  custom YAML path, absolute.

## 6. Confirm the workflow shape

Once `WORKFLOW_PATH` is chosen and the server can start (all env vars
gathered), start it briefly (or use an already-running one) and call
`get_workflow_diagram()` — renders live from the YAML as a mermaid
`stateDiagram-v2`, one per work-item type. Show it to the user (paste
the mermaid block; most terminals/editors render it, or point them to
an Obsidian ```` ```mermaid ```` block) and confirm this is the process
they expect before finalizing — cheaper to catch a wrong workflow file
here than after work items exist against it.

If the server can't start yet (values still missing, plugin not
running), skip this step rather than blocking setup on it — note to
the user it's worth running once things are live.

## 6b. Which personas

The server is one process for the whole session — it serves whichever
persona's token accompanies each call, no per-role process or
launch-time `--role` anymore. Ask the user (AskUserQuestion) which
persona(s) they need tokens for this session (`business-analyst`,
`architect`, `qa`, `dev`, `code-reviewer`, `security-reviewer`,
`human`, one or several) and what actor name each should use.

## 7. Write .env, mint tokens, and the mcp config

Write `.env` in this repo from the gathered values (never print the
API key, thumbprint, or token secret back to the user in chat — write
directly to the file). Generate `SESSION_TOKEN_SECRET` (a random
32+ character string) if the user has none yet.

For each persona chosen in step 6b, mint its token and hand it to the
user (tokens themselves are safe to show — they're not secret material
the way the signing key is, just unforgeable proof of a role/actor):

```sh
dotnet dnx AgentWorkflow.Mcp@0.1.0-beta --yes -- mint-token --workflow default --role <role> --actor <actor>
```

Tell the user plainly: **the agent must be told, in its own
instructions (a `CLAUDE.md`, a system prompt, or similar — not this
skill), to send its token as the `token` argument on every
AgentWorkflow tool call.** Nothing forwards it automatically; skipping
this step means every call gets rejected for no token, and mixing up
which persona's token an agent uses is only bounded by the agent
actually reading its own instructions correctly (the persona-file-read
guard that would enforce this server-side doesn't exist yet).

If this skill is running from the `agentworkflow` plugin: nothing else
to do — the plugin's bundled `.mcp.json` (single `workflow` entry, no
role/actor args) is already active.

If instead running from the `samples/claude-code/` folder directly
(no plugin installed), also:

1. Copy `<agentworkflow-repo>/samples/claude-code/mcp.json` to
   `.mcp.json` here. Values are already `${VAR}` refs — no per-file
   edits needed.
2. Copy `settings.json` → `.claude/settings.json` (merge if one
   exists — don't clobber existing hooks/permissions). Its `PreToolUse`
   hook still identifies itself by `--role`/`--actor` CLI args (a
   separate path from the MCP server, unaffected by tokens).
3. If this is a VS Code workspace, offer to also copy
   `vscode.settings.json` → `.vscode/settings.json`
   (`terminal.integrated.env.*`) so integrated terminals inherit the
   vars without manually sourcing `.env`. Flag before writing:
   `.vscode/settings.json` is not gitignored by default — check this
   repo's `.gitignore` first, warn the user if it would commit secrets.

Confirm to the user what was written and what still needs manual
action (e.g., `dotnet pack` the server to a local NuGet feed if not
already published — see AgentWorkflow's `docs/user-guide.md#setup`).

## Non-negotiables

- Never write a real secret into `.mcp.json`, `settings.json`, or chat
  output — only `.env`.
- Never overwrite an existing `.env`/`.mcp.json`/`.claude/settings.json`
  without confirming with the user first (diff or summarize what would
  change).
- If any discovery step is genuinely ambiguous (multiple vaults,
  multiple plugin configs, port not default), ask — don't pick
  silently.
