# Checkpoint — AGENTWF-US-001 (2026-09-26)

Branch `claude/festive-ptolemy-51hj1j`. Build clean, 2353 tests green at 59c178c.

## Item state

- Item `status: test-planned` (Rev 6: typed items + hierarchy).
- Done: T0, T1, T2, T3, T4, T5, T6, T8.
- In progress (lost with session; restart from here):
  - T5 done (890da2c, reviewed clean).
  - T9 merged incl. review fixes (eef6905, f1a3247, 0569b64); final re-review pending.
  - T7 merged incl. review fixes (a163d23); re-review pending; F-52 guard
    exemption for obsolete/cancelled still to implement; F-51 review
    children to design.
  - Spec synced (7fc12bd): TD, T5/T9/T10 entries updated; new task T19
    (unify `ReconcileReport`/`StoreReport`, after T9). qa still to apply
    the Test Plan amend list (TP-06/37/41/235/89 + new lines) noted by the
    architect.
- Next: see spec › Delivery order (M1 read-only → M2 writes → M3 pipeline;
  Mermaid export, T19, T16 legacy migration + F-49 deferred to end).
- Open gates: F-9 (live plugin: MOVE atomicity/rename-onto-existing,
  `permanent` DELETE, object replace, dot folders), F-10 (per-subagent MCP
  scoping).

## Process notes

- Roles run as subagents per `.agents/*.md`; work item file is the vault
  stand-in; dev in isolated worktrees, orchestrator merges + reviews.
- Cloud setup: `apt-get install dotnet-sdk-10.0`; xunit v3 templates via
  downloaded nupkg if `dotnet new install` fails.
