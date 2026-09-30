---
name: setup-agentworkflow
description: Guided setup of the AgentWorkflow MCP server in this repo — discovers what it can, asks for the rest, writes .env and copies the client config samples.
---

# Setup AgentWorkflow MCP

Goal: Successfully configure access to the AgentWorkflow MCP per role, select or create a workflow, and assign role access tokens to personas.

- Properly configured `.env`, `.mcp.json`, `.claude/settings.json`
- Configure Workflow
  - Select or create
  - Specify in configuration
    - Environment variables
      - `WORKFLOW_PATH`
- Configure work item access 
  - Discover or request configuration values
  - Work item systems
    - Obsidian
      - Environment variables
        - `OBSIDIAN_BASE_ADDRESS`, `OBSIDIAN_TOKEN`, `OBSIDIAN_NOTES_FOLDER`
- Configure MCP access
  - Create/assign role-based access tokens
  - Environment variables
    - `SESSION_TOKEN_SECRET`
      - A shared HMAC secret the skill can generate if the user has none yet.

Run these steps in order. Each is best-effort discovery, falling
through to AskUserQuestion only for what can't be found or verified.

## 1. Configure the work item system
Have the user select an option from the available work item systems and configure per system, starting with automatic discovery and falling back to asking the user for the details.

### 1.1 Obsidian
Configuration
  - Vault Folder
    - Not persisted, kept as reference by you for next steps.
    - Do not scan, only determine from context or `.mcp.json`, falling back to user prompt
  - Notes Path
    - Env var: `OBSIDIAN_NOTES_FOLDER`
      - Vault root relative path to notes
    - Default: vault folder root
    - Options: From vault folder, read the directories (including subdirectories), truncate to make them vault root relative, and present as options to the user for selection.
  -  REST API
    - Local REST API plugin stores its config at `<vault>/.obsidian/plugins/obsidian-local-rest-api/data.json`
    - Address
      - Env var: `OBSIDIAN_BASE_ADDRESS`
      - Source: Address prefixed by https, default port is 27124. If not found, try an address prefixed by http.
    - Access Token
      - Env var: `OBSIDIAN_TOKEN`
      - Source: Plugin config `apiKey` (or similarly named field). If nothing clearly similar, fallback to user.

If the plugin isn't running yet, or the probe fails: tell the user to
start Obsidian + the plugin first, don't fall back to an unset
thumbprint silently — confirm with the user whether they want to skip
pinning (loopback `http` instead) or start the plugin and retry.

## 2. Workflow configuration
Goal: populate the `WORKFLOW_PATH` environment variable.

### 2.1 Locate or create a workflow file
Create a distinct list of workflow options by
- read the environment variable, prefix the option with: `Configured: `
- scan the codebase working directory for workflow files (format: *.workflow.yaml)
- include option to create a new workflow with the text: `Create a workflow`
- format: '#. <workflow name> (<workflow path>) where # is the option sequence and workflow name is the id from the workflow file

If the user selects to create a workflow, guide them through creation (e.g. types, states, transitions, stages)

When the workflow is selected or created, get its file path and store it in the `WORKFLOW_PATH`.

### 2.2 Verification

- Get workflow mermaid diagram
  - Start MCP server briefly (or use an already-running one)
    - If the server can't start yet
      - Tell the user why (values still missing, plugin not running)
      - Make one attempt at resolution with user (e.g., start work item system, verify config)
      - If still not working, skip this step rather than blocking setup on it
        - Note to the user it's worth running once things are live.
  - Call `get_workflow_diagram()`
    - This is a Mermaid `stateDiagram-v2` of the selected workflow, one per work-item type.
  - Show it to the user
    - This should be displayed in a way that renders the diagram rather than the raw text. Legible and interactive if possible.
  - Confirm this is the process they expect before finalizing
    - If No, go back to step 2.1

## 3. Write .env and generate token secret

Write `.env` in this repo from the gathered values (never print the
API key, thumbprint, or token secret back to the user in chat — write
directly to the file). Generate `SESSION_TOKEN_SECRET` (a random
32+ character string) if the user has none yet.

## 4. Role and access token assignment

Run the configure-role skill to mint tokens for each persona/role combination.

## 5. Store config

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
