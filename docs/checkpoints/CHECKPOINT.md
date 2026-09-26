# Checkpoint — AGENTWF-US-001 (2026-09-26)

Branch `claude/festive-ptolemy-51hj1j`. Build clean, 962 tests green at 0559920.

## Item state

- Item `status: test-planned` (Rev 6: typed items + hierarchy).
- Done: T0, T1, T2, T3, T4, T6, T8.
- In progress (lost with session; restart from here):
  - **T5** needs-revision (review of f0ec29a). Fix list:
    1. `Reconciliation.cs:157` reuse `TypeOf`'s `undeclared-type` (target = type name); fix `TypedItemTests.cs:22-23`.
    2. `WorkflowPolicy.PermittedTriggers` takes `ItemContext`, applies gates for transitions without `when` (TP-41).
    3. New `ViolationCode.NotReady` (`not-ready`) for readiness wrong state/stage/parent state (`Readiness.cs:140`).
    4. Quantifier semantics once, on `Quantifier` (`Rollups.cs:317-346`).
    5. `ItemTypeDefinition.Initial` non-null in Domain; nullable only in T7 YAML DTO; drop `Initial!` (`OutputApplier.cs:239`).
  - **T9** Obsidian reader: partial work saved as `docs/checkpoints/T9-wip.patch`
    (base 66736ee; `git apply --3way` onto head, then finish). Reader
    contract: extra parent values → `parent` relations; accept
    `aw-create-nonce`; suffixes ASCII letters, case-insensitive unique.
  - Spec synced (7fc12bd): TD, T5/T9/T10 entries updated; new task T19
    (unify `ReconcileReport`/`StoreReport`, after T9). qa still to apply
    the Test Plan amend list (TP-06/37/41/235/89 + new lines) noted by the
    architect.
- Next after those: T5/T9 reviews → T7 (definition adapter), T18 (id
  allocator), then T10/T11/T16/T17 per Parallelism.
- Open gates: F-9 (live plugin: MOVE atomicity/rename-onto-existing,
  `permanent` DELETE, object replace, dot folders), F-10 (per-subagent MCP
  scoping).

## Process notes

- Roles run as subagents per `.agents/*.md`; work item file is the vault
  stand-in; dev in isolated worktrees, orchestrator merges + reviews.
- Cloud setup: `apt-get install dotnet-sdk-10.0`; xunit v3 templates via
  downloaded nupkg if `dotnet new install` fails.
