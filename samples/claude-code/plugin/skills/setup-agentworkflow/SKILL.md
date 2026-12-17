---
name: setup-agentworkflow
description: Set up AgentWorkflow in this project by running the package's one-command `setup`, after choosing a store (file by default, or Obsidian) and a workflow.
---

Setup is one command; this skill only gathers its inputs.

1. Store: ask the user which: `file` (default, plain markdown files in `.agentworkflow/items`, nothing to install) or `obsidian`. File: skip to step 2.
   Obsidian only: the `obsidian` command must work in a terminal. If not, tell the user to start Obsidian and enable its command line.
2. Workflow: list `*.workflow.yaml` in the repo, offer them plus "Create a workflow" (use the `author-workflow` skill). Pass the chosen path as `--workflow`.
3. Run:
   File: `aw setup --client claude --workflow <path> [--store-root <abs dir>]`
   Obsidian: `aw setup --client claude --store obsidian --workflow <path> [--notes-folder <vault-relative folder>]`
4. Tell the user to restart Claude Code, then run `configure-role` to mint tokens. Other AI tools in the same project: add them with `--client claude,cursor,vscode` or `generic`; they share one key pair.
5. Warn: the generated private key (`~/.agentworkflow/keys/<project>.private.pem`) mints any role. Agents run as the user and can read it: deny it in their host permissions (`Read(~/.agentworkflow/keys/**)`).

`setup --client claude` writes `.agentworkflow/local.env`, `.mcp.json`, `.claude/agentworkflow.md`, the `CLAUDE.md` import, skills and docs. This plugin is optional once `setup` has run.
