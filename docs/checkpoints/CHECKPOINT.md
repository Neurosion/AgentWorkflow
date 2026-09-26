# Checkpoint — AGENTWF-US-001 (2026-09-26)

Branch `claude/festive-ptolemy-51hj1j`. Build clean, 2744 tests, 0 failed (94f87fc+).

## State

- **M1 (read-only server) built + reviewed fixes merged:** 5 read tools, per-role tool
  lists, settings only from the install folder, `store-unavailable`, actor id charset
  check, definition loads before serving. Setup: `docs/running.md`.
- Done: T0–T9 (T10 needs re-review of its fix commits e114513..ec6ee36).
- M2 designed (architect, 2c44f20): F-56 effects (T20–T22), F-50 assignment (T23–T24),
  extends T11/T12/T17. Decisions F-58. Pending: BA aligns effect ACs with the `effect`
  transition requirement; qa adds/amends TPs (TP-360/361 + list under "F-56 / F-50").
- Small follow-ups: F-57 sample `done` gate ignores abandoned reviews (T7 config).
- **Lean plan built:** T11 writer, T18 ids, T12 claim/flags/decisions, T20–T22 effects,
  T17 submit+rollups+effects, T14 client samples. T17 reviewed; fix merged.
  Deferred: T23/T24 assignment (+ TransitionRecord.Cause persistence), reconcile
  effect warnings, T13, T15, T16/F-49 legacy, T19, Mermaid/reporting.
  **Before real use: run F-9 live checks on a scratch vault** (samples/claude-code/README.md).
- Next: T10 re-review → BA/qa spec sync → M2 build: T18, T20 → T21 ∥ T22 → T11 (F-9
  live check, local) → T12 ∥ T17 → T23/T24.
- M3: T13, T14 (F-10), T15. Deferred to end: Mermaid export, describe_position /
  workflow_summary, T19, T16 legacy migration + F-49, custom fields.
- Open gates: F-9 (live plugin), F-10 (per-subagent MCP scoping).

## Process

- Roles = subagents per `.agents/*.md`; work item file = vault stand-in; dev in
  worktrees, orchestrator merges only on `failed: 0`, every task gets code review
  (+security where input/IO is involved).
- User preferences: working system first, gold plating last; data-driven workflow
  behavior (no hardcoded process logic); decide technical calls, ask product ones.
- Cloud setup: `apt-get install dotnet-sdk-10.0`; xunit v3 templates via nupkg.
