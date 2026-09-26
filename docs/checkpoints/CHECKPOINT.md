# Checkpoint — AGENTWF-US-001 (2026-09-26, late)

Branch `claude/festive-ptolemy-51hj1j`. **RED: 3 of 2530 tests fail at dd8e42b** — T10 tests
assume the pre-F-51 sample kanban (T7 49f4198 and T10 built in parallel). Fix first:
`RoleToolsTests.Sample_role_gets_exactly_its_tools(security-reviewer)`,
`GetContextTests.No_parent_sections_without_a_declaration`,
`ItemReadTests.Derived_state_returns_rule_names_from_the_definition`
(update to the new sample: review types, removed story review-pass derived rules).

## State

- **M1 (read-only server) built:** T10 merged (9e0803e); server starts, per-role tool
  lists, 5 read tools. Setup: `docs/running.md`.
- Done: T0–T6, T8, T9. T7 merged (loader + review fixes a163d23).
- In flight when session ended (re-run if no result landed):
  - T10 review = needs-revision: [Medium] Program.cs:7 content root = working dir →
    planted appsettings.json can redirect Workflow:Path / Obsidian:BaseAddress (API key
    exfil); use ContentRootPath = AppContext.BaseDirectory + fix docs/running.md:7.
    Low: actor id charset check before T11. Open for James: add `store-unavailable`
    code (reviewer + orchestrator recommend yes). No startup race today.
  - T7 dev done (49f4198, merged); T7 re-review pending (check removed story review-pass derived rules).
    sample review children (config only; TP-50, 58, 262, 350–356). Then T7 re-review.
- Next (M2): T18 id allocator → T11 writer (F-9 live check, local) → T12 ∥ T17.
  Architect first: F-56 generic transition effects (supersedes F-55), F-50 assignee.
- M3: T13, T14 (F-10), T15. Deferred to end: Mermaid export, describe_position /
  workflow_summary, T19, T16 legacy migration + F-49.
- Open gates: F-9 (live plugin), F-10 (per-subagent MCP scoping).

## Process

- Roles = subagents per `.agents/*.md`; work item file = vault stand-in; dev in
  worktrees, orchestrator merges, every task gets code review (+security where
  input/IO is involved).
- User preferences: working system first, gold plating last; data-driven workflow
  behavior (no hardcoded review/process logic); decide technical calls, ask product ones.
- Cloud setup: `apt-get install dotnet-sdk-10.0`; xunit v3 templates via nupkg.
