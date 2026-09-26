# AgentWorkflow

C# stdio MCP server that enforces a YAML-defined kanban workflow over work items stored as Obsidian notes (Local REST API plugin). One server process per role; agents move work only through its tools.

## Why

- Enforce the workflow, don't trust prompts: illegal moves, wrong roles, missing output, unmet gates and dependencies are refused with every reason at once, and nothing is written.
- Stateless: every call reads the store. Obsidian is the source of truth; humans see and edit the same notes.
- Process as data: types, states, transitions, roles, gates, rollups, effects live in YAML. Code names none of them.

## Features

- Typed items (story, task, finding, review, flag… as defined) with per-type state machines and parent/child rules.
- Leases and `claim_next` ordering (held, assigned, stage order, priority, id); readiness checks incl. dependencies and parent state.
- `submit` with JSON Schema output validation, guards, `when` routing, child creation, review findings, transition effects (JsonLogic), rollup gates and advances.
- Decisions (`ask_decision` / `answer_decision`), flags, assignment.
- Per-role tool surface derived from the definition.
- File scope: Claude Code PreToolUse hook blocks edits outside the claimed item's globs (fail closed).
- Reporting: `workflow_state` (item or store), `get_workflow` (json or Mermaid).
- Safe store access: token-checked `PATCH` only (never `PUT`), temp note + MOVE creates, pinned TLS.

## Quick start

```sh
dotnet build && dotnet test
dotnet build src/AgentWorkflow.Mcp -c Release
```

Run one role (Obsidian + Local REST API plugin running):

```sh
export Workflow__Path=$PWD/samples/kanban.workflow.yaml
export Obsidian__ApiKey=<plugin key> Obsidian__NotesFolder="Work Items"
dotnet src/AgentWorkflow.Mcp/bin/Release/net10.0/AgentWorkflow.Mcp.dll --role dev --actor dev-1
```

Claude Code: copy `samples/claude-code/mcp.json` → `.mcp.json` and `settings.json` → `.claude/settings.json`, fill paths/thumbprint; details in [user guide](docs/user-guide.md#setup).

## Status and limits

- Run the F-9 live checks (`samples/claude-code/README.md`) on a scratch vault before real use; plugin write behaviour is unverified live.
- Legacy notes (no `type` frontmatter) are read-only until migration (T16).
- F-10: per-subagent MCP scoping unverified; use one Claude Code session per role.
- Submits from stage states need a lease, so human-only moves out of them (sample: finding `wont-fix`) can't be fired yet.

## Docs

- [User guide](docs/user-guide.md): concepts, setup, workflow YAML, operations, troubleshooting.
- [Agent instructions](docs/agent-instructions.md): agent loop, per-tool reference, CLAUDE.md block.
- [Developer guide](docs/dev-guide.md): architecture, flows, extending, testing.
- Spec: `docs/work-items/AGENTWF-US-001.md`. Status: `docs/checkpoints/CHECKPOINT.md`.
