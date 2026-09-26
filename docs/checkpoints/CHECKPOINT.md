# Checkpoint — AGENTWF-US-001 (2026-09-26, end of cloud budget)

Branch `claude/festive-ptolemy-51hj1j`. Build clean, 2893 tests, 0 failed, 1 skipped
(on-disk casing test needs a case-insensitive filesystem).

## Built

- Read path (T2–T10), YAML definitions (T7), Obsidian transport/reader/writer
  (T8, T9, T11), child ids (T18), claim/flags/decisions (T12), submit + rollups (T17),
  data-driven transition effects (T20–T22), assignment (T23/T24), file-scope hook
  (T13), client samples (T14), reliability pass (uncommitted-effect warning,
  partial-write/race tests), reporting (`workflow_state`, `get_workflow` json|mermaid,
  F-59), integration tests (T15), report unify (T19), file-scope on-disk casing.
- Setup: `docs/running.md`, `samples/claude-code/` (mcp.json, settings.json with vault
  deny + PreToolUse hook, README with live checks).

## Before real use

- Run the F-9 live checks on a scratch vault (samples/claude-code/README.md).
- F-10 unverified: use one Claude Code session per role.
- Existing (legacy-format) notes are read-only until T16.

## In flight at session end

- Docs pass (may be lost): clean stale docs (src/AgentWorkflow.Mcp/README.md, .mcp/server.json,
  CLAUDE.md), write README.md, docs/user-guide.md, docs/dev-guide.md,
  docs/agent-instructions.md (AI usage guidance + paste-ready block). Re-run if absent.

## Deferred

- T16 legacy migration + F-49; custom fields; `check-vault` live-check command.

## Process

- Roles = subagents per `.agents/*.md`; work item file = vault stand-in; merge only on
  `failed: 0`; one dev pass + one combined code/security review per task.
- User preferences: working system first, gold plating last; data-driven workflow
  behavior; decide technical calls, ask product ones.
- Cloud setup: `apt-get install dotnet-sdk-10.0`; xunit v3 templates via nupkg.
