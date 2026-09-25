---
id: AGENTWF-US-001
title: Build C# stdio MCP workflow-enforcement server over normalized work-item stores
status: defined
owner: ""
blocked: "no"
tags:
  - work-item
repo: AgentWorkflow
supersedes: "[[WI-075]]"
---

# AGENTWF-US-001 - Build C# stdio MCP workflow-enforcement server over normalized work-item stores

Rev 6 (2026-09-25): scope change (user): definition-declared item types,
hierarchy, rollups, configurable finding modeling. Requirements updated;
Technical Direction, Tasks, Test Plan pending redesign.

## Description

- Pipeline agents mutate vault notes directly (PowerShell scripts + Obsidian
  REST). Whole-file `PUT` ignores `If-Match` and hand-rebuilds frontmatter,
  which is the root cause of the data-loss bugs (WI-035, WI-050 F-2,
  WI-054-class). Agents also misuse `status: reviewed` because status and
  review outcome aren't structurally separate.
- Workflow rules live in prompts. Agents drift from them, and every stage
  reads the whole note (WI-079 ≈ 45 KB ≈ 11k tokens per read).
- A fixed two-level model (item + embedded tasks/flags/findings) can't give
  children their own lifecycle: tasks had no path to done (F-31), review
  findings resolve all-or-nothing, flags can't be routed as items. So item
  types and their hierarchy come from the definition, not code.
- Build: a stateless C# stdio MCP server that acts as policy enforcement point
  and anti-corruption layer:
  - The workflow is configuration. It declares item types (e.g. story, task,
    finding, flag), each with its own states and transitions, the allowed
    parent→child types, and rollup rules that gate a parent on its
    children. The server enforces it: legal transitions, role gating,
    guards, rollups, schema-checked stage output.
  - Children are first-class items: own state, lease, claim, submit, and
    file scope where the type declares one.
  - How review feedback is modeled (finding child items, or records on the
    review activity) is chosen per workflow; child items are the default.
  - Humans answer parked decisions through the same server, so resume is
    a checked transition, not a hand edit.
  - Hooks extend enforcement to non-MCP actions: file edits are checked
    against the claimed item's declared file scope.
  - Each stage gets only the context slice it needs.
  - Normalized read/write ports over work-item stores (Obsidian first;
    GitHub/Linear/Jira later).
  - No workflow state is held in AgentWorkflow. The work-item store is the
    only source of truth.
- Not in scope: orchestration/dispatch (which agent runs next, retries,
  wake-ups), hosting agents, LLM middleware, being a tracker.

## Use Cases

- As a pipeline agent, I want to query work items by type/status/owner/tags/
  relations/parent/sections through one abstraction, so that query logic
  doesn't change when the backend changes.
- As a pipeline agent, I want to claim the next item of any type for my
  role, so that I only ever see items in a stage state my role owns.
- As a pipeline agent, I want only the context my stage needs, so that
  tokens and drift go down.
- As a pipeline agent, I want to submit stage output and have the server
  validate it and move the item to the only legal next state, so that I
  can't skip or invent transitions.
- As a pipeline agent, I want `raise_flag` and `ask_decision` as the only
  ways out of a stage, so that I never get stuck and never route around the
  workflow.
- As a pipeline agent, I want writes to use compare-and-swap, so that
  concurrent edits (agents or humans) fail loudly instead of clobbering.
- As an architect/qa/dev role, I want `status` and activity outcomes
  (review-pass, test-run, merge, build) tracked separately, so that
  "in-review, clean" and "in-review, needs revision" are distinguishable
  without abusing `status`.
- As the maintainer, I want the workflow defined in configuration (YAML
  today, tracker-native later), so that changing the kanban doesn't need a
  code change.
- As a future integrator, I want work items and workflow definitions behind
  the same generic read/write ports, so that a non-Obsidian backend is an
  adapter, not a redesign.
- As a pipeline agent, I want typed relations (depends-on, blocks,
  references, parent, child) read and written canonically, so that relation
  semantics don't depend on scraping prose.
- As the dashboard, I want transition timestamps written automatically, so
  that cycle time and throughput can be computed.
- As an agent whose stage works a child type (e.g. dev on tasks), I want to
  claim exactly one ready child item at a time, so that I never start work
  whose dependencies aren't met or that another agent holds.
- As a human, I want to answer a parked item's pending decision with
  `answer_decision`, so that the item resumes where it stopped.
- As the maintainer, I want an agent's file edits checked against its
  claimed item's declared file scope, so that agents can't change files
  outside the unit they own.
- As the maintainer, I want to declare item types, each bound to its own
  states and transitions, so that stories, tasks, findings and flags each
  follow their own lifecycle without code changes.
- As the maintainer, I want to declare which child types each type allows,
  so that the hierarchy's shape is configuration.
- As the maintainer, I want rollup rules that gate a parent's transitions on
  its children's states, so that a story can't finish with unfinished tasks
  or open findings.
- As the maintainer, I want a rollup rule to optionally advance the parent
  when all its children of a type reach a state, so that no agent pushes the
  parent by hand.
- As a reviewer, I want each finding filed as its own child item of the
  reviewed item, so that findings are fixed and verified one by one.
- As the maintainer, I want to choose per review stage whether findings are
  child items or records on the review activity, so that light workflows
  don't pay for per-finding items.
- As a pipeline agent, I want `raise_flag` to create the flag as its own
  child item, so that each flag is routed and resolved on its own lifecycle.
- As an agent working a child item, I want the parent sections my stage
  declares in my context, so that I see direction and plan without reading
  the whole parent.

## Acceptance Criteria

Query / read
- Given a query predicate over type/status/owner/tags/relations/parent/
  sections, when a field is outside the adapter's declared capabilities,
  then the result is an explicit `NotSupported(field)`, never a silently
  empty or partial result.
- Given `get_context(item, stage)`, when called, then it returns only the
  sections the stage's projection declares, not the whole note.
- Given an untyped prose mention of a work-item id, when parsed, then it
  becomes a `references` relation.
- Given a typed relation written to an Obsidian item, when read back, then
  it round-trips to the same canonical kind and is stored as a frontmatter
  wikilink.
- Given a query by parent, when run, then it returns that item's direct
  children, each with its type.
- Given a child-type stage whose projection declares parent sections (e.g.
  task ← story Technical Direction, Test Plan), when `get_context` is
  called, then those parent sections are included and no others.

Enforcement
- Given a role and a workflow definition, when `claim_next(role)` is called,
  then it returns only items (any type) in a stage state that role owns,
  with no live lease held by another actor, and atomically (token-checked)
  sets owner + lease expiry.
- Given `submit(item, output)`, when the output fails the stage schema or
  any guard (DoR, DoD, lease, role, rollup), then it is rejected with every
  failing reason, and nothing is written.
- Given a valid `submit`, when accepted, then the item moves to the single
  legal next state of its type and a transition record
  `{from, to, role, at}` is written in the same token-checked write.
- Given a role session, when tools are listed, then only tools legal for
  that role are exposed.
- Given `raise_flag` or `ask_decision`, when called in any stage, then it is
  always permitted. `ask_decision` parks the item in its type's park state
  and appends to the decisions queue.
- Given an item whose persisted state couldn't have been reached by a legal
  transition (e.g. a human edit), when read, then it is returned with a
  reconcile flag, not trusted silently.
- Given a status value not declared for the item's type (e.g. `reviewed`,
  or a task-only status on a story), when written, then it is rejected by
  definition lookup, not by a string check in the tool layer.

Types and hierarchy
- Given a definition, when loaded, then every item type declares its own
  states, initial state and transitions; every type with a stage has
  exactly one park state; a reference to an undeclared type or to another
  type's state fails load.
- Given an item, then it has exactly one declared type; an item with no or
  an undeclared type is read with a blocking reconcile violation.
- Given allowed parent→child type pairs, when a child is created under a
  parent whose type doesn't allow the child's type, then it is rejected and
  nothing is written.
- Given any item, then it has at most one parent and is never its own
  ancestor; a write that would break this is rejected, and a persisted
  break is read with a blocking reconcile violation.
- Given a child item, then its state, lease, transitions, activities,
  flags and decisions are its own; a write to it changes neither its parent
  nor its siblings except through a declared rollup.
- Given two agents claiming or submitting two different children of one
  parent concurrently, then both succeed.
- Given a stage output, when it creates children, then only child types that
  stage declares are accepted; it may change a child it created only while
  that child is in its type's initial state, else `rejected`.
- Given a child whose parent is missing, or whose type isn't allowed under
  its parent's type (e.g. hand edit), when read, then it carries a blocking
  reconcile violation.

Rollups
- Given a gate rule (parent type, parent target state, child type, child
  states all children must be in or none may be in), when a parent
  transition to that target would violate it, then it is rejected naming
  each offending child id + state, and nothing is written.
- Given the sample definition, when a story transitions to `done` while a
  child task isn't in a dependency-satisfying state or a child finding is
  non-terminal, then it is rejected.
- Given rollup rules, then they count direct children only; a type with no
  rule is never gated by its children.
- Given an advance rule (child type, child state, parent trigger), when an
  accepted child write leaves every child of that type in that state, then
  the parent fires that trigger with a transition record in the same
  operation.
- Given an advance rule whose parent move fails or is illegal, then the
  child write stands, and reading the parent reports a reconcile violation
  naming the unfired rule.
- Given a persisted parent state that violates a gate rule (hand edit or
  torn write), when read, then it carries a reconcile violation naming the
  rule and the offending child.
- Given a rule referencing an undeclared type, state, trigger, or a
  parent→child pair not allowed, when loaded, then load fails.

Claiming (any type)
- An item is ready when: it is in its stage's entry state with no live
  lease held by another actor; its parent (if any) is in a state the stage
  declares (sample: task only while story `in-progress`); every
  `depends-on` item of it and of its ancestors is in a state its own type
  declares dependency-satisfying (F-29); every sibling dependency is in a
  state its type declares sibling-satisfying (sample task: `in-review`,
  `done`).
- Given an agent with no live claim, when it claims, then it is assigned
  exactly one ready item (lowest parent `priority` first, unset last, then
  child order; top-level items by own `priority`), with owner + lease
  expiry set in one token-checked write.
- Given a successful claim, then the result carries item id, type, parent
  id, the item's declared file scope (if its type has one), and lease
  expiry.
- Given an agent already holding a live claim, when it claims again, then
  it gets that same item back and no second item is assigned.
- Given two agents claiming concurrently, then at most one is assigned a
  given item; the loser's write fails on the token and it is not assigned
  that item.
- Given an item leased by another actor whose lease has expired, then it is
  ready (stealable); given the agent's own expired lease, then it still
  holds the item until another actor steals it.
- Given no ready item, when claiming, then the result is `no-ready-task`
  listing each blocked candidate with its unmet reason (dep id + status,
  parent state, or lease holder), and nothing is written.
- Given an agent's accepted submission, then its claim on that item is
  released in the same write.
- The item an agent holds a live claim on is the "claimed item" for file
  scope checks.
- Given the sample definition, then a task moves `in-review → done` through
  its own review stage, so cross-item task dependencies on `done` can be
  met (supersedes F-31).

Review feedback
- Given a review stage, then it declares its feedback mode: `child-items`
  (naming the finding type) or `activity-records`; undeclared means
  `child-items`. `child-items` whose finding type isn't an allowed child of
  the reviewed type fails load.
- Given a review submit, when outcome is `findings` with no finding, or
  `clean` with any finding, then it is rejected as `schema-invalid`.
- Given `child-items` mode and an accepted review submit with N findings,
  then N child items of the finding type are created under the reviewed
  item, each in its initial state, with the review activity, in the same
  operation.
- Given `child-items` mode, when one finding moves through its type's
  transitions (e.g. fixed, verified), then its siblings and the review
  activity are unchanged.
- Given `activity-records` mode and an accepted review submit with
  findings, then findings are stored as records on the review activity, no
  child item is created, and the activity stays unresolved until a stage
  that declares it resolves that activity kind is accepted.

Flags
- Given `raise_flag(item, category, text)` on an item of any type in any
  state, then a child item of the definition's flag type is created under
  it in the flag type's initial state; the item's state and lease are
  unchanged.
- Given a definition, when loaded, then the flag type must be an allowed
  child of every type, else load fails.
- Given a flag item, then it moves only through its own type's transitions,
  by the roles those transitions declare.

Decisions
- Given an item in its type's park state with a pending decision, when a
  human calls `answer_decision(item, answer)`, then the answer, answerer,
  and time are written onto the item's decision entry, and the item returns
  to the state it was in before `ask_decision`, with a transition record,
  in one token-checked write.
- Given an agent role session, when tools are listed, then
  `answer_decision` is absent; when it is called anyway, then it is
  rejected as `role-denied` and nothing is written.
- Given an item not in its type's park state, when `answer_decision` is
  called, then it is rejected and nothing is written.
- Given `ask_decision` on a child item, then only that child is parked; its
  parent and siblings are unchanged.

File scope
- Given a type that declares file scope, its items carry a list of glob
  patterns relative to the repo root.
- Given a PreToolUse hook on a file-editing tool, when it calls
  `check_file_scope(item, path)` with a path matching the claimed item's
  scope, then the edit is allowed.
- Given a path outside the item's scope, when checked, then the edit is
  blocked with a reason naming the path and the declared scope.
- Given a path that normalizes outside the repo root (e.g. `..`, absolute
  path elsewhere), when checked, then it is blocked, never matched against
  globs un-normalized.
- Given an item whose type declares no file scope, an empty scope, or no
  claimed item, when checked, then the edit is blocked with reason
  `no-file-scope` (fail closed).
- Given the server is unreachable or errors, when the hook runs, then the
  edit is blocked (fail closed).

Derived state
- Given status `in-review`, a `{review-pass, clean}` activity and no open
  finding, then derived `reviewed` is true. Given an open finding (a
  non-terminal finding child in `child-items` mode, or an unresolved
  `{review-pass, findings}` in `activity-records` mode), then derived
  `needs-revision` is true. Neither is persisted or settable.
- Given a definition, then derived-state rules are declared per type and may
  test the item's activities or its direct children's types and states.

Persistence / concurrency
- Given any write, when it reaches Obsidian, then it is a `PATCH` with
  `targetType`/`target`/`operation` and a real `ifMatch`, never a
  whole-file `PUT` (enforced by fitness test).
- Given a stale concurrency token, when writing, then the write fails with
  `PreconditionFailed`, nothing changes, and there is no automatic retry.

Structure
- Given the solution, then projects are `AgentWorkflow.Domain`,
  `.Application`, `.Infrastructure`, `.Mcp`, `.Tests` in `AgentWorkflow.slnx`.
- Given layer rules: Domain → nothing; Application → Domain;
  Infrastructure → Application, Domain; Mcp → Application, plus
  Infrastructure as composition root only. A fitness test enforces this.
- Given rollout order, when tools ship, then read-only tools ship before any
  write/enforcement tool.
- Given the sample definition, then it declares story, task, finding and
  flag types with parent→child pairs story→task, story→finding,
  task→finding, any→flag, and one review stage in each feedback mode.

## Definition of Done (item-specific)

Delta on the fixed pipeline DoD only.
- Local builds only (waived in cloud, F-3): every deviation from the
  ArchitectureDSL-generated structure is recorded as a flag, so the DSL gap
  list is grounded in a real app.

## Technical Direction

### Stack

- `net10.0`, `TreatWarningsAsErrors`, shared props in `Directory.Build.props`;
  `AgentWorkflow.slnx`.
- Mcp host from `dotnet new mcpserver -t local` (stdio, `ModelContextProtocol`).
- Tests: xUnit v3 (Microsoft.Testing.Platform), Shouldly, NSubstitute,
  AutoFixture + `AutoFixture.Xunit3`. No `AutoFixture.AutoNSubstitute`: 4.18.1
  caps NSubstitute < 6 (NU1608).
- `global.json`: SDK `10.0.100`, `rollForward: latestFeature`, so local
  10.0.3xx and cloud apt 10.0.1xx both resolve.
- Mcp is self-contained on publish only: tests reference it, and NETSDK1151
  forbids referencing a self-contained exe.
- Infrastructure packages, added by the task that needs them via
  `dotnet add` (no hand pins): YamlDotNet, JsonSchema.Net (System.Text.Json
  native, draft 2020-12; medium confidence it's the best-maintained option,
  swap is adapter-local).
- Clock: `TimeProvider` injected in Application. Domain takes
  `DateTimeOffset now` as an argument, so policy stays deterministic.
- Aspire deferred (user, 2026-09-25): the MCP client spawns stdio servers, so
  an AppHost can't launch them usefully. Add one with the first non-stdio
  service.

### Domain model

Aggregates
- `WorkItem`: id, title, state, lease, `Priority` (`int?`, lower first,
  read-only; F-22), tags, relations, tasks, flags,
  sections, activities, transitions, decisions. Commands record
  `PendingChanges` (see Writes).
- `WorkflowDefinition` (read-only): states (flagged terminal / park;
  terminal ones may carry `satisfies-dependencies`, F-29), stages, transitions, derived-state rules. `Create(...)` checks invariants
  and returns `Outcome<WorkflowDefinition>`.
- `TransitionRecord {from, to, role, actor, at, task?}` lives on the item;
  task status changes are recorded too (`task` set). Split it
  out only if the dashboard needs cross-item history the store can't query.

`WorkflowDefinition` parts
- `StageDefinition`: state, role, `unit` (`item` | `task`), lease
  duration, projection (`SectionName[]`), output `SchemaRef?`, and an
  output map. Task stages add: task entry status (dev:
  `backlog`), task submit target (dev: `in-review`), same-item dependency
  threshold (dev: `in-review`).
- Output map: the only way stage output reaches the item, applied on an
  accepted `submit` in the same save (F-15). Each part is declared per
  stage; undeclared parts in the output → `schema-invalid`.
  - `sections`: output field → `SectionName`.
  - `activities`: allowed `ActivityKind`s. Output `activities: [{kind,
    outcome, note}]` → `AppendActivity` (task-scoped on task stages).
  - `resolves`: `ActivityKind`s whose unresolved activities on the same
    item (task) are resolved when this stage's submit is accepted. For
    example, dev resolves `review-pass` findings; no agent discretion.
  - `relations`: allowed `RelationKind`s (never `references`). Output
    `relations: {kind: [ids]}` → `SetRelations(kind)`, replacing that
    kind.
  - `tasks`: bool. Output `tasks: [..]` → `UpsertTask` by id. A task past
    its entry status can't be changed → `rejected`.
- `initial`: the state new items start in. It anchors reconcile for items
  with no history.
- Task settings (definition-level YAML `tasks:` block):
  - `TaskStates`: ordered list (sample: `backlog`, `in-review`, `done`).
    "In-review or later" means by position in this list. Task in-progress
    is derived (entry status + live lease), not stored. Each status may
    carry `satisfies-dependencies` (sample: `done`); that is what "done"
    means for a cross-item task dependency (F-29), replacing "last status".
  - `TaskMoves`: `TaskMove(from, to, roles)`, the only legal task status
    changes (F-30). Sample: `backlog → in-review` (dev),
    `in-review → done` (code-reviewer).
- `TransitionDefinition`: from, target, trigger, roles, `when` (optional
  output-field match), `GuardRef[]`. `TransitionTarget` = `State(name)` |
  `ReturnToOrigin` (the `from` of the transition that entered the current
  state; used by the park exit). Submit targets differ by output (e.g.
  review clean vs findings) via `when`, and exactly one must match.
- `GuardRef(name, args)`; `SchemaRef` is an opaque string the definition
  source resolves. Domain never sees a JSON Schema type.
- `DerivedStateRule(name, state, activityKind, outcome, unresolvedOnly)`.
  `reviewed`/`needs-revision` are rules in the sample definition, not
  hardcoded properties, because `in-review` is configuration.
- Load-time invariants: every referenced state declared; transitions sharing
  (from, trigger, role) are distinguished by `when`; guard names known
  (resolver check in T7); exactly one park state, entered by trigger
  `ask`, left only by trigger `answer` with `ReturnToOrigin` and a
  human-only role set.
- F-29/F-30 invariants: `satisfies-dependencies` only on terminal states;
  at least one item state and one task status carry it. Moves: both
  statuses declared, `from ≠ to`, non-empty roles, no duplicate
  (from, to). Every task stage's `entry → submit target` is a declared
  move whose roles include the stage role.

Value objects: `WorkItemId`, `TaskId`, `WorkflowId`, `StateName`,
`RoleName`, `ActorId`, `SectionName`, `FileScope` (repo-relative globs), `TriggerName`, `ActivityKind`,
`ActivityOutcome`, `RelationKind`, `ConcurrencyToken`, `Lease(owner,
expires)`, `Versioned<T>`.
- `StateName` values come from the definition, never a fixed set.
- `ActivityKind`/`ActivityOutcome`/`RelationKind`/`ViolationCode`:
  well-known statics + `Custom`.

Entities: `Activity` (append-only; `Resolve` is the only mutation),
`Relation`, `Flag`, `PipelineTask` (id, title, status, `Lease?`,
`FileScope`, `DependsOn: TaskDependency[]`),
`TaskDependency(WorkItemId Item, TaskId? Task)`: `Task` null = item dep;
`Item` = own id = same-item task dep; else cross-item task dep (F-23),
`Decision(question, options, askedBy, askedAt, answer?, answeredBy?,
answeredAt?)`; pending = last decision without an answer.

Results
- Expected failures are values, not exceptions: `Outcome<T>` =
  `Ok(T)` | `Failed(IReadOnlyList<Violation>)`;
  `Violation(ViolationCode code, string message, string? target)`.
- Codes: `not-found`, `not-supported`, `precondition-failed`, `rejected`,
  `undeclared-state`, `illegal-transition`, `ambiguous-transition`,
  `role-denied`, `lease-held`, `guard-failed`, `schema-invalid`,
  `unreachable-state`, `no-file-scope`, `out-of-scope`,
  `path-outside-root`, `no-ready-task`, `dependency-unmet`,
  `untracked-history`, `malformed-lease`.
- Severity is not on `Violation` or the code. `Outcome.Failed` is always
  blocking; only `Reconcile` has warnings, via `ReconcileReport` (F-20).
- Exceptions only for faults (I/O, 5xx, bugs). Mcp maps both to tool errors
  in one place.

`WorkflowPolicy` (pure domain service)
- `PermittedTriggers(def, item, actor, now)`: feeds `list_permitted_actions`.
- `Evaluate(def, item, actor, trigger, output, now) →
  Outcome<TransitionDefinition>`: role, lease, `when`, then every guard.
  Accumulates all violations; no short-circuit.
- `Reconcile(def, item) → ReconcileReport(Blocking, Warnings)` (F-17,
  F-20); both `IReadOnlyList<Violation>`, `IsBlocking` = any blocking.
  Returned as a read-time annotation, never persisted by a read.
  - Blocking (`undeclared-state`, `unreachable-state`): undeclared item or
    task status; last `to` ≠ status (item, or per task); illegal
    `from → to` in history; a task history step that isn't a declared
    `TaskMove` or whose record role isn't on it (F-30); parked with the
    last decision answered; not parked with an unanswered decision.
  - Blocking violations reject every write except `raise_flag` and
    `answer_decision`, so a human can fix the item or the agent can flag
    it. The fix is a hand edit that makes the item consistent; the server
    never auto-repairs.
  - Warning (`untracked-history`): empty history with a non-`initial`
    state. This covers every pre-existing vault item; the first
    transition starts the chain. Non-blocking. Per task: no task records
    and status ≠ first task status → same warning, target = task id.
  - Malformed `lease` shape (missing owner or expiry, bad timestamp):
    `malformed-lease` warning, target = item or task id; treated as no
    lease (claimable). The mapper sets `Lease` null and keeps the raw value
    in `MalformedLease` (item and task), which `Reconcile` reads.
  - Out of scope: a well-formed hand-edited `lease` owner or expiry is
    indistinguishable from a real claim, since leases carry no history.
    The token still protects concurrent writes.
- `Derive(def, item) → StateName[]`: derived states; never stored.

Guards
- `IGuard { string Name; IReadOnlyList<Violation> Check(GuardContext ctx); }`
  (empty = pass). Sync: all inputs are loaded before policy runs. A future
  guard needing I/O gets its data pre-fetched into the context by the use
  case.
- `GuardContext`: definition, item, actor, transition, `StageOutput`, now.
- `StageOutput` wraps a `JsonElement` (BCL).
- `IGuardResolver.Resolve(GuardRef) → IGuard`: Domain port, keyed-DI
  implementation in Infrastructure.
- Domain guards: `sections-present`, `fields-present` (DoR/DoD are
  configured combinations). Role and lease checks are built into `Evaluate`
  (always on, not configurable).
- `output-schema` guard (Infrastructure): compiles every `SchemaRef` at
  definition load (fail fast) and validates `StageOutput`.

Lease and claiming
- One tool, `claim_next(role)`: role must equal the session role, else
  `role-denied`. The role's stage `unit` picks the mode. A role owning
  several stages tries them in definition order.
- Item stage: if the actor already holds an item lease (own, not stolen)
  on an item in a stage state for its role, return that item and refresh
  its expiry. Otherwise lease the next claimable item:
  `Lease(actor, now + leaseDuration)`, no state change. Parked items aren't
  in a stage state, so they aren't returned.
- Task stage: sets the lease on one task; the item lease is unused, so
  several agents can work tasks of one item in parallel.
  1. The actor already holds a task lease (own, not stolen, expired or
     not) → return that task and refresh its expiry. This is the renew
     path; no second task.
  2. Otherwise, collect candidates: items in the stage state, sorted by
     item `priority` ascending (unset last, then id), then task order.
  3. `TaskReadiness.Check(def, stage, item, task, deps, actor, now)`
     (pure) → `Violation[]`. It checks: task status is the task entry
     status; no live lease held by another actor; item `depends-on` items
     and `TaskDependency` item deps are in a `satisfies-dependencies`
     state; same-item task deps are at or past the threshold; cross-item
     task deps are at a `satisfies-dependencies` task status (F-29). The
     use case pre-fetches dependency items (the policy stays sync).
     - A dep in a terminal state without the flag (sample: `obsolete`,
       `cancelled`) never satisfies: `dependency-unmet`, message names
       the state and that it is terminal. The dependent stays blocked
       until a human edits the dependency list; no auto-unblock.
  4. First ready → lease it in one token-checked save. None →
     `no-ready-task`, carrying every candidate's violations (dep id +
     status, or lease holder); nothing written.
  5. The loser of a race gets `precondition-failed`; no auto-retry. The
     token is per note, so claims of different tasks in one item also
     collide.
  - Result: `{item, task, fileScope, leaseExpires}` (task null for item
    stages).
- Expiry only makes the unit claimable by others. The holder passes the
  lease check while `lease.owner == actor`, even after expiry. A steal
  changes the owner and the token, so nothing is lost.
- Task-stage `submit(item, output)` targets the actor's held task: it moves
  the task to the submit target and clears its lease in the same save.
  The move (current status → submit target) must be a declared `TaskMove`
  for the actor's role, else `illegal-transition`, nothing written (F-30).
  Same check for an output-map `tasks` upsert that changes an existing
  task's status. When
  every task has reached that target, the same save also fires the item
  transition with trigger `tasks-complete` (guard `all-tasks-at`). Item
  stages are unchanged.

Decisions and flags (F-16)
- `ask` transitions aren't declared in YAML; declaring one fails load.
  `Create` synthesizes `ask` from every stage state to the park state, for
  that stage's role. So E5 holds by construction.
- `ask_decision`: appends a `Decision` and moves to the park state in one
  save.
  - The actor must hold the item lease (item stage) or a task lease on the
    item (task stage). Own expired, unstolen leases count. Otherwise
    `lease-held`.
  - Parked or terminal items have no stage, so `ask` → `illegal-transition`
    (use `raise_flag`). No nested park, so `ReturnToOrigin` never loops.
- Leases are untouched by ask and answer. While parked, the holder's lease
  may expire. After the answer, the holder resumes via `claim_next`
  (re-entry below), or another actor steals the item once the lease has
  expired.
- `answer_decision` fires trigger `answer`: records answer, answerer and
  time on the pending `Decision` and moves to `ReturnToOrigin`, with a
  transition record, in one save. Not in park state → `illegal-transition`;
  agent role → `role-denied`; nothing written either way.
- Human sessions connect as `--role human` (role name from the definition,
  not hardcoded). No agent role may appear on an `answer` transition (load
  invariant).
- The decisions queue is a query (`status == park state`), not a separate
  store: one note, one change set, no cross-note atomicity, no
  `IDecisionQueue` port.
- `raise_flag` appends a `Flag`. No state or lease change. Always permitted;
  not a definition transition.

File scope
- `PipelineTask.FileScope`: globs relative to the repo root, declared by the
  architect per task.
- `FileScopePolicy.Check(item, task, actor, relativePath) → Outcome`
  (Domain, pure):
  1. Normalize: `\` → `/`, collapse `.`/`..`. Rooted, drive-qualified or
     escaping the root → `path-outside-root`. Globs never see an
     unnormalized path.
  2. `no-file-scope` if: the task's lease isn't held by the actor, the
     lease isn't live, or the scope is empty (fail closed; the agent renews
     via `claim_next`).
  3. No glob match → `out-of-scope`, message names path + scope.
- Glob matching via `IGlobMatcher` (Domain port; Infrastructure uses
  `Microsoft.Extensions.FileSystemGlobbing`, in-memory match). Ordinal,
  case-sensitive: a case mismatch blocks, never allows.
- The server holds no repo root: the hook converts the edited path to be
  relative to the nearest `.git` ancestor of its realpath'd cwd, so worktrees
  work (F-18).
- Entry points:
  - MCP tool `check_file_scope(item, task, path)`.
  - CLI verb `hook pre-tool-use --actor <id>` (the Claude Code hook
    command). It reads the hook's stdin JSON (`tool_input.file_path`,
    `cwd`), resolves the claimed task (live task lease owner; more than one
    → block), and prints the reason to stderr.
- Client-side path handling, in the hook verb (F-18; only the client sees
  the filesystem):
  1. Repo root = nearest ancestor of `cwd` containing `.git` (a dir, or a
     file for worktrees), then realpath.
  2. Realpath the target: resolve links on every existing segment; for a
     new file, resolve the parent.
  3. Real path outside the real root → `path-outside-root`. Otherwise
     relativize, then run the server-side `FileScopePolicy` checks above.
     A symlink inside the repo pointing outside is blocked here.
- Fail closed:
  - The verb exits 2 on every non-allow outcome, including any exception
    and its own store timeout (`HookOptions.Timeout`, shorter than the
    client's hook timeout). Claude Code only blocks on exit 2, so no other
    non-zero code is ever returned.
  - Residual risk: if the client can't spawn the binary at all, that's the
    harness's failure mode, outside the server. T14's sample documents it.

### Ports

Domain (persistence):

```csharp
public interface IReader<TId, TAggregate>
{
    ProviderCapabilities Capabilities { get; }
    Task<Versioned<TAggregate>?> GetAsync(TId id, CancellationToken ct);
    IAsyncEnumerable<Versioned<TAggregate>> QueryAsync(ISpecification<TAggregate> spec, CancellationToken ct);
}

public interface IWriter<TId, TAggregate>
{
    Task<Outcome<ConcurrencyToken>> SaveAsync(TAggregate aggregate, ConcurrencyToken expected, CancellationToken ct);
}
```

- `IWorkItemReader : IReader<WorkItemId, WorkItem>` adds
  `GetSectionsAsync(id, sections, ct)` for projections.
- `IReader<WorkflowId, WorkflowDefinition>`; no writer (YAGNI).
- `ISpecification<T>` predicate tree: And/Or/Not/FieldEquals/FieldIn/
  TagContains/RelationTo/SectionMatches, plus in-memory `IsSatisfiedBy`.
- `ProviderCapabilities.Check(spec) → Violation[]`. Use cases call it before
  `QueryAsync`; unsupported → `not-supported`, never a partial result.
- `SaveAsync` writes only `PendingChanges`. A stale `expected` →
  `precondition-failed` with nothing written, and no retry.

Application
- `IActorContext`: role + actor id from `--role`/`--actor`.
- Context projection is `StageDefinition.Projection`; no separate port.
- Each use case does one read → policy → one `SaveAsync`.

### Writes: change set → PATCH (resolves the F-7 IWriter question)

- The generic `IWriter` + recorded `WorkItemChange`s stays. Rev 1's
  per-command port gave no more atomicity: each command was still several
  PATCHes.
- Changes: `LeaseSet`, `StateSet`, `TransitionAppended`, `ActivityAppended`,
  `ActivityResolved`, `SectionReplaced`, `RelationsReplaced(kind)`,
  `FlagAppended`, `TaskUpserted`, `DecisionsReplaced`. None
  carries the whole note.
- The Obsidian adapter sends one PATCH per change, in this order: sections,
  activities, flags, tasks, relations, decisions, transitions, and `status`
  last as the commit marker. `lease` is one object field, and `tasks` is
  replaced whole, so an item claim or a task claim is one PATCH.
- The first PATCH carries `expected`. 412 → `precondition-failed`, nothing
  written.
- A failure mid-sequence leaves `last transition.to ≠ status`, which
  `Reconcile` flags on the next read. So Domain and Application don't change
  whether or not the store applies a change set atomically.
- Token chaining: use the version PATCH returns if it returns one (F-9).
  Otherwise re-GET the document-map between PATCHes. The remaining risk is a
  concurrent edit to the same target inside that gap; a targeted PATCH never
  touches other targets.

### Obsidian layout

- Frontmatter: `status`, `lease: {owner, expires}`, `tags`, one list of
  `"[[id]]"` per relation kind, `activities: [..]`,
  `transitions: [{from, to, role, actor, at}]`,
  `decisions: [{question, options, asked-by, asked-at, answer,
  answered-by, answered-at}]` (whole-list `replace` on answer: frontmatter
  has no item update).
- Activities and transitions go in frontmatter because derived states must
  be JsonLogic-queryable. The cost is frontmatter size, offset by projected
  reads. Adapter-local and reversible.
- `priority`: optional integer; missing or non-integer → `null` (sorted
  last; pinned, no violation).
- `tasks: [{id, title, status, lease, scope, depends-on}]` in frontmatter,
  so readiness and held claims are JsonLogic-queryable, and a claim
  replaces one field. Task prose stays in the body `## Tasks`, keyed by id.
- Task `depends-on` `[[id]]` → `TaskDependency`: a task id in the same note
  → same-item task; matches `TaskIdPattern` (reader option, default
  `^(?<item>.+)-T\d+$`) → cross-item task, item = `item` group; else item.
- Body: sections by heading. `## Flags` keeps the existing bullet format.
- `references` relations are derived on read from prose id mentions and
  never persisted.

### Obsidian adapter

- Token: `GET /vault/{path}` with `Accept:
  application/vnd.olrapi.document-map+json` → `version`.
- Content: `GET /vault/{path}` with `Accept: text/markdown` → raw note;
  T9 parses frontmatter and headings. Always after the version GET: a write
  in between leaves an older token, so the next save gets 412, never a lost
  update (F-24).
- Writes: `PATCH /vault/{path}` with a JSON instruction + `ifMatch`; 412 →
  `precondition-failed`. `PUT /vault/` is forbidden (fitness test).
- Query: `POST /search/` JsonLogic. Supported: FieldEquals, FieldIn,
  TagContains, And/Or/Not, SectionMatches (regexp), single-hop RelationTo.
  Multi-hop traversal and cross-item aggregation → `not-supported`.
- `IOptionsMonitor<ObsidianOptions>`, never `IConfiguration`.

Verified constraints (Obsidian plugin, from the WI-075 pass)
- `PATCH` JSON instruction + `ifMatch`; a stale token → 412, file untouched.
- `version` comes from the document-map accept header.
- `Markdown-Patch-Version` defaults to 2; never send 1.
- Frontmatter has no remove-item: read, filter, then `replace` the whole
  field.
- A JSON body against a heading target → 400 InvalidPatchInstruction; use a
  markdown body for heading targets.

### Enforcement layers

The MCP server can't force a client to use it. Enforcement holds only with
all of these:

1. No other write paths. Pipeline agents get no obsidian MCP and a
   Write/Edit deny on the vault path (sample config in T14).
2. Every mutation passes `WorkflowPolicy`, and rejections carry every reason.
3. Role-scoped tools, one server entry per role (`--role dev`). ModelContextProtocol
   2.1.0: register all tools once, then add
   `WithRequestFilters(b => b.AddListToolsFilter(..).AddCallToolFilter(..))`.
   - ListTools drops tools the role can never use. The role → tools map is
     computed from the definition: `claim_next` if the role owns a stage, `submit` if the role is on any transition; read tools,
     `raise_flag` and `ask_decision` for agent roles; `answer_decision`
     only for roles on an `answer` transition; `check_file_scope` for
     roles that own a task-claiming stage.
   - The CallTool filter rejects the same set, because clients can call
     unlisted tools.
   - Per-item legality isn't expressed in the list (tools take an item
     argument); `list_permitted_actions` + `Evaluate` handle it. No
     `list_changed` needed.
   - Per-subagent server scoping in Claude Code: F-10.
4. Hooks cover non-MCP actions: a PreToolUse hook on edit tools runs the
   `hook pre-tool-use` verb, fail closed.
5. Reconcile on read: an unreachable state is annotated, not trusted.

### MCP tool surface

- Read (ship first): `get_work_item`, `query_work_items`,
  `get_context(item, stage)`, `get_derived_state`, `list_permitted_actions`.
  Item results carry `reconcile` violations.
- Enforcement: `claim_next(role)`, `submit(item, output)`,
  `raise_flag(item, category, text)`,
  `ask_decision(item, question, options)`,
  `check_file_scope(item, task, path)`.
- Human: `answer_decision(item, answer)`.
- Status/owner/section/activity/relation writes are Application commands
  behind these tools, never agent-visible.
- `ask_decision` is queue-based (the human may be away). MCP elicitation
  (Claude Code ≥ v2.1.76) is an optional fast path when a human is attached;
  not in this item.

### Workflow definition source

- YAML file adapter. `workflow.schema.json` (embedded resource) validates on
  load. Path comes from `IOptionsMonitor<WorkflowOptions>`.
- Sample `samples/kanban.workflow.yaml` mirrors the vault pipeline: backlog →
  defined → architected → test-planned → in-progress → in-review → done;
  obsolete/cancelled terminal (`done` alone `satisfies-dependencies`);
  task statuses + moves as above; `awaiting-human` park with a `human`-only
  `answer` exit. Includes
  `reviewed`/`needs-revision` derived rules and per-stage output schemas
  under `samples/schemas/`.
- Mermaid export (~20 lines) for docs and dashboard.
- Tracker-native definitions (Jira, GitHub Projects, Linear) come later.
  Legal moves = the tracker's rules ∩ ours; AgentWorkflow is never looser.

### Rejected alternatives

- LangGraph / Temporal as the state engine: a second source of truth, and
  the engine is the smallest part. Temporal fits later as an orchestrator
  calling these tools.
- Stateless library: configured in code, and Domain can't reference it; ~150
  lines by hand is cheaper. Revisit only for hierarchical states.
- Elsa / Workflow Core: too heavy; second source of truth.
- Langflow: one more MCP client, not a host for enforcement.
- Per-command provider port (rev 1): no atomicity gain over change set →
  PATCH, and not DRY across aggregates.
- Separate decisions store: needs cross-note atomicity with the park
  transition.
- Async `IGuard`: forces the policy async for no current need; pre-fetching
  keeps it pure.

### Open decisions

- Flags as their own item type (`FLAG-NNN`, `parent` link): deferred.
  `Flag` stays an entity on `WorkItem`.

### Technical tests (key)

- Domain: `Outcome` accumulation; `Evaluate` returns every violation; a
  `when` tie → `ambiguous-transition`; lease held by another live actor →
  `lease-held`, expired-but-own → pass; `Reconcile` flags a torn write
  (transition appended, status not); derived states have no setter and
  aren't in `PendingChanges`; undeclared state → `undeclared-state` at load
  and at transition; `answer` returns to the pre-ask state (incl. from
  `in-review`), agent role → `role-denied`, non-parked → rejected; file
  scope: `../x`, `/etc/x`, `C:\x`, `a/../../x` → `path-outside-root`,
  empty scope / unclaimed / other lease holder → `no-file-scope`, case mismatch
  → `out-of-scope`; expired own lease → `no-file-scope`. Task claim:
  readiness per dep kind; held claim returned + renewed; steal only after
  expiry; `no-ready-task` lists reasons; priority then task order; submit
  releases the lease; the last task fires `tasks-complete`. Obsolete dep
  → `dependency-unmet`, never ready; cross-item task dep met only at a
  flagged status; undeclared task move → `illegal-transition` at submit,
  `unreachable-state` in reconcile.
- Definition: the sample loads; the schema rejects an unknown key; an unknown
  guard name or schema ref fails load; Mermaid output is stable.
- Obsidian (fake `HttpMessageHandler`): no `PUT`; change order puts `status`
  last; 412 → `precondition-failed` with no further PATCH; unsupported spec
  → `not-supported` before any HTTP call; relation round-trip.
- Mcp: the ListTools/CallTool filters hide and reject per role
  (`answer_decision` absent for agent roles); `Outcome` → tool-error
  mapping; CLI verb exit codes 0/2.

### Parallelism

T2 → {T3, T4, T8}. T3 → T6. {T3, T4} → T5. {T5, T6} → T7. {T6, T8} → T9.
{T5, T7, T9} → T10. T9 → T11 (F-9 gate). T10 → T13. {T10, T11} → T12.
{T12, T13} → T14 (F-10 gate), T15. T2–T6 are pure Domain and need no
Obsidian.

## Test Plan

- Format: `TP-NN [task] check`. Tests live in the task's `T/...` scope.
  Ids are grouped per task (gaps intended).
- UC-n = nth use case above; AC ids = group letter + position
  (Q query, E enforcement, C task claiming, D decisions, S file scope,
  V derived state, P persistence, X structure).
- Time: inject `FakeTimeProvider` / `now`; no wall clock, no sleeps.

### Traceability — use cases

| UC | Test cases |
|---|---|
| UC-1 query via one abstraction | TP-45, TP-46, TP-73, TP-80 |
| UC-2 claim next for role | TP-100, TP-101, TP-102, TP-104 |
| UC-3 stage context only | TP-74, TP-81 |
| UC-4 submit → only legal next state | TP-30–TP-32, TP-42, TP-108, TP-109, TP-117, TP-141 |
| UC-5 raise_flag / ask_decision always out | TP-14, TP-27, TP-41, TP-44, TP-112, TP-113, TP-119 |
| UC-6 compare-and-swap writes | TP-62, TP-91, TP-107, TP-140, TP-146 |
| UC-7 status vs activity outcomes | TP-15, TP-36, TP-42, TP-83, TP-117, TP-118 |
| UC-8 workflow in config | TP-20–TP-28, TP-50–TP-56 |
| UC-9 generic ports | TP-45, TP-47, TP-73 |
| UC-10 typed relations canonical | TP-18, TP-42, TP-71, TP-72, TP-95, TP-117 |
| UC-11 transition timestamps | TP-11, TP-109 |
| UC-12 one ready task per agent | TP-37, TP-38, TP-102–TP-107, TP-146 |
| UC-13 human answer_decision | TP-12, TP-34, TP-114, TP-115, TP-144 |
| UC-14 file edits vs task scope | TP-120–TP-134, TP-145 |

### Traceability — acceptance criteria

| AC | Test cases |
|---|---|
| Q1 unsupported field → `NotSupported(field)` | TP-46, TP-73, TP-80 |
| Q2 `get_context` = projection only | TP-74, TP-81 |
| Q3 prose id → `references` | TP-71 |
| Q4 typed relation round-trip, frontmatter wikilink | TP-72, TP-95 |
| E1 `claim_next` entry state, no live lease, token-checked | TP-100, TP-101, TP-104, TP-107 |
| E2 failing submit → every reason, nothing written | TP-30, TP-42, TP-53, TP-108 |
| E3 valid submit → single next state + record, one write | TP-11, TP-109, TP-117, TP-141 |
| E4 tools listed per role | TP-84, TP-85, TP-87 |
| E5 raise_flag/ask_decision always permitted; ask parks | TP-14, TP-27, TP-41, TP-44, TP-112, TP-113, TP-119 |
| E6 unreachable persisted state → reconcile flag | TP-35, TP-43, TP-76, TP-82, TP-92, TP-119, TP-142, TP-147 |
| E7 undeclared status rejected by definition lookup | TP-21, TP-56, TP-116 |
| C1 readiness rules | TP-37, TP-38 |
| C2 exactly one task, priority then order, one write | TP-16, TP-102 |
| C3 claim result fields | TP-103 |
| C4 re-claim returns same task | TP-104, TP-148 |
| C5 concurrent claim → one winner | TP-107, TP-146 |
| C6 foreign expired stealable; own expired still held | TP-33, TP-38, TP-104, TP-105 |
| C7 `no-ready-task` with reasons, nothing written | TP-106 |
| C8 accepted task submit releases claim, same write | TP-110 |
| C9 live claim = claimed task for scope | TP-123, TP-127 |
| D1 answer written, return to pre-ask state, one write | TP-12, TP-34, TP-114, TP-144 |
| D2 `answer_decision` hidden + `role-denied` for agents | TP-84, TP-115, TP-143 |
| D3 not parked → rejected, nothing written | TP-13, TP-115 |
| S1 scope = repo-relative globs | TP-04 |
| S2 in-scope path allowed | TP-120, TP-126, TP-134 |
| S3 out-of-scope blocked, reason names path + scope | TP-120, TP-126, TP-145 |
| S4 escaping path blocked before glob | TP-121, TP-125, TP-128, TP-131–TP-134 |
| S5 no scope / no claim → `no-file-scope` | TP-123, TP-126, TP-127, TP-145 |
| S6 server unreachable/error → hook blocks | TP-126, TP-129, TP-130 |
| V1 derived `reviewed`/`needs-revision`, not persisted/settable | TP-17, TP-36, TP-83, TP-117, TP-118 |
| P1 PATCH + `ifMatch`, never PUT (fitness) | TP-60, TP-61 |
| P2 stale token → `PreconditionFailed`, no change, no retry | TP-62, TP-91, TP-140 |
| X1 five projects in `.slnx` | TP-66 |
| X2 layer rules fitness | existing `LayerDependencyTests`, TP-67 |
| X3 read-only tools ship first | TP-87 |

### Test cases

T2 — primitives
- [x] TP-01 [T2] `Outcome` combine keeps every violation in order; any `Failed` → `Failed`; `Failed` with zero violations not constructible.
- [x] TP-02 [T2] Id/name value objects reject null, empty, whitespace; equality ordinal, case-sensitive.
- [x] TP-03 [T2] `Lease` live iff `now < expires`: `now == expires` expired, `expires − 1 tick` live.
- [x] TP-04 [T2] `FileScope` accepts repo-relative globs; rejects empty glob, rooted (`/x`, `C:\x`), and `..`-containing globs; empty list allowed (policy fails closed).
- [x] TP-05 [T2] `ActivityKind`/`ActivityOutcome`/`RelationKind`/`ViolationCode`: well-known strings round-trip; unknown → `Custom`, no throw.

T3 — `WorkItem`
- [x] TP-10 [T3] Each command records exactly its expected `WorkItemChange`s; no change carries the whole note.
- [x] TP-11 [T3] `ApplyTransition` sets state + appends `{from,to,role,actor,at=now}` in one `PendingChanges`; `ApplyTaskTransition` sets task status + appends a record with `task` set.
- [x] TP-12 [T3] `AnswerDecision` fills answer/by/at on the last unanswered decision only; earlier decisions unchanged.
- [x] TP-13 [T3] `AnswerDecision` with no pending decision → `Failed`, zero changes.
- [x] TP-14 [T3] `RaiseFlag` appends flag with next free `F-N`; no state/lease change recorded.
- [x] TP-15 [T3] `Activity` append-only; `ResolveActivity` on unknown/already-resolved → `Failed`.
- [x] TP-16 [T3] `ClaimTask`/`ReleaseTask` → exactly one `TaskUpserted`; item lease untouched.
- [x] TP-17 [T3] No command/setter for derived states; `PendingChanges` never holds one.
- [x] TP-18 [T3] `SetRelations(kind)` replaces only that kind; `references` not settable.

T4 — `WorkflowDefinition`
- [x] TP-20 [T4] `Create` returns every invariant violation at once, not the first.
- [x] TP-21 [T4] Transition/stage/rule referencing an undeclared state (e.g. `reviewed`) → `undeclared-state`.
- [x] TP-22 [T4] Same (from, trigger, role) without distinguishing `when` → load fails.
- [x] TP-23 [T4] Park: 0 or 2 park states; exit not `answer`; target not `ReturnToOrigin`; agent role on `answer` → each fails.
- [x] TP-24 [T4] `TaskStates` "at or past" by position; unknown task status → not at/past.
- [x] TP-25 [T4] Boundaries: duplicate state names fail; empty states fail; `initial` undeclared or missing fails; minimal valid (one stage + park) loads.
- [x] TP-26 [T4] Derived rule on undeclared state/activity → load fails.
- [x] TP-27 [T4] Declared `ask` transition → load fails; `Create` synthesizes exactly one `ask` per stage state → park, role = that stage's role; none from park, terminal or non-stage states.
- [x] TP-28 [T4] Output map: `relations` listing `references` → load fails; task-stage entry/submit/threshold not in `TaskStates` → load fails.

T5 — policy
- [ ] TP-30 [T5] `Evaluate` with wrong role + foreign live lease + 2 failing guards → all 4 violations.
- [ ] TP-31 [T5] `when` picks clean vs findings target; both match → `ambiguous-transition`; none → `illegal-transition`.
- [ ] TP-32 [T5] Trigger not declared from current state → `illegal-transition`.
- [ ] TP-33 [T5] Lease check: foreign live → `lease-held`; own expired → pass; no lease / foreign expired → rejected.
- [ ] TP-34 [T5] `ReturnToOrigin` = `from` of the transition into park, from `in-review` and from a task-stage state.
- [ ] TP-35 [T5] `Reconcile`: undeclared state; last `to` ≠ state; illegal `from → to` in history; clean → empty; returns only, records no change.
- [ ] TP-36 [T5] `Derive`: in-review + clean → `reviewed`; unresolved findings → `needs-revision`; resolved findings → neither; other state → neither.
- [ ] TP-37 [T5] `TaskReadiness` one case per rule (task status, foreign live lease, item dep not done, same-item dep below/at/past threshold, cross-item dep in-review vs done); all failures returned with dep id + status or lease holder.
- [ ] TP-38 [T5] Foreign expired task lease → ready.
- [ ] TP-39 [T5] `AllTasksAtGuard`: all at target pass; one below fails; 0 tasks fails (no vacuous pass).
- [ ] TP-40 [T5] `SectionsPresent`/`FieldsPresent`: missing, empty, whitespace-only → fail.
- [ ] TP-41 [T5] `PermittedTriggers` = triggers `Evaluate` would accept (sans output); includes `ask` only for the lease holder in a stage state; excludes `answer` for agents.
- [ ] TP-42 [T5] `OutputApplier`: `sections` → `ReplaceSection`; `activities` → `AppendActivity` (task-scoped on task stage); `relations` → `SetRelations` replacing only that kind; `tasks` → `UpsertTask` by id. Undeclared part or disallowed kind → `schema-invalid`; task past entry status → `rejected`; all violations accumulated, zero commands on failure.
- [ ] TP-43 [T5] `Reconcile` severity: blocking (`undeclared-state`/`unreachable-state`) for undeclared task status, task last `to` ≠ task status, illegal task `from → to`, parked with last decision answered, not parked with unanswered decision. Empty history at `initial` → clean; empty history elsewhere → `untracked-history` warning only. Malformed item/task lease → `malformed-lease` warning only. Blocking and warnings land in the right `ReconcileReport` list.
- [ ] TP-44 [T5] `Evaluate(ask)`: item stage needs own item lease; task stage needs own task lease on the item; own expired unstolen passes; none/foreign → `lease-held`; parked or terminal → `illegal-transition`.

T6 — ports
- [ ] TP-45 [T6] `IsSatisfiedBy` per node, nested And/Or/Not; empty And = true, empty Or = false.
- [ ] TP-46 [T6] `ProviderCapabilities.Check` returns one `not-supported` per unsupported field (target = field), recursing into Not/Or.
- [ ] TP-47 [T6] Multi-hop `RelationTo` / aggregation → `not-supported`.

T7 — definition adapter
- [ ] TP-50 [T7] Sample `kanban.workflow.yaml` loads; states, park, human `answer`, derived rules match the vault pipeline; no declared `ask`, synthesized asks present per stage.
- [ ] TP-51 [T7] Schema rejects unknown key, missing required key, wrong type; error carries YAML path.
- [ ] TP-52 [T7] Unknown guard name or unresolvable/uncompilable `SchemaRef` → load fails (fail fast).
- [ ] TP-53 [T7] `OutputSchemaGuard`: invalid output → `schema-invalid` with every schema error; valid → pass.
- [ ] TP-54 [T7] Mermaid export byte-stable across runs (snapshot).
- [ ] TP-55 [T7] Missing/empty/unreadable definition file → fault; never a partial definition.
- [ ] TP-56 [T7] YAML with `reviewed` as a target state not declared → rejected by definition lookup.

T8 — transport (+ `T/Architecture`)
- [x] TP-60 [T8] Fitness: no `PUT` against `/vault/` anywhere in `src/AgentWorkflow.Infrastructure`.
- [x] TP-61 [T8] PATCH JSON body has `targetType`/`target`/`operation` + `ifMatch` (no `If-Match` header); `Markdown-Patch-Version` never `1`.
- [x] TP-62 [T8] 412 → `precondition-failed`; handler invoked once (no retry).
- [x] TP-63 [T8] Heading target → markdown body; frontmatter target → JSON body.
- [x] TP-64 [T8] Token taken from document-map `version`.
- [x] TP-65 [T8] 5xx/timeout → exception (fault), not `Outcome`; item id with `..`, `/`, `\` or rooted → rejected before any HTTP call; spaces/unicode URL-encoded.
- [x] TP-66 [T8] `AgentWorkflow.slnx` lists exactly the five projects.
- [x] TP-67 [T8] Mcp references Infrastructure types only in the composition root (not enforced by `LayerDependencyTests` today).

T9 — reader
- [ ] TP-70 [T9] Note → `WorkItem`: frontmatter fields, sections by heading, tasks, activities, transitions, decisions, `## Flags` bullets.
- [ ] TP-71 [T9] Prose id → `references`; deduped; self-id excluded; ids already typed not duplicated; ids in code fences pinned (excluded).
- [ ] TP-72 [T9] `"[[id]]"` per kind → canonical kind; `[[id|alias]]`, `[[id#h]]` → same id; bare id string → reconcile violation, not silent.
- [ ] TP-73 [T9] `JsonLogicTranslator` per supported node; unsupported → `not-supported`, zero HTTP calls.
- [ ] TP-74 [T9] `GetSectionsAsync` returns only requested headings (with subheadings); missing heading → absent, not error.
- [ ] TP-75 [T9] Malformed frontmatter (see fuzz) → `Failed`/reconcile, never unhandled exception.
- [ ] TP-76 [T9] Item or task `lease` missing owner, missing expiry, or bad timestamp → no lease + reconcile warning; well-formed lease read as-is (hand edits undetectable, pinned).

T10 — read path
- [ ] TP-80 [T10] `query_work_items` with unsupported field → `NotSupported(field)`, never `[]`.
- [ ] TP-81 [T10] `get_context` returns exactly projection sections; unknown item/stage → `not-found`.
- [ ] TP-82 [T10] `get_work_item` carries `reconcile` violations with severity (blocking and warning).
- [ ] TP-83 [T10] `get_derived_state` returns rule names from definition.
- [ ] TP-84 [T10] Role → tools map computed from the sample definition (architect, qa, dev, reviewers, human): `claim_next` iff role owns a stage; `submit` iff on a transition; `answer_decision` human only; `check_file_scope` task-stage roles only.
- [ ] TP-85 [T10] CallTool for unlisted tool → `role-denied`; reader substitute `DidNotReceive`.
- [ ] TP-86 [T10] Every `ViolationCode` maps to a tool error; exception → tool error without stack trace/internal paths.
- [ ] TP-87 [T10] T10 build exposes no write/enforcement tool for any role.
- [ ] TP-88 [T10] Missing/unknown `--role` or missing `--actor` → startup fails, no tools served.

T11 — writer
- [ ] TP-90 [T11] PATCH order: sections, activities, flags, tasks, relations, decisions, transitions, `status` last.
- [ ] TP-91 [T11] First PATCH carries `expected`; 412 → `precondition-failed`, zero further PATCHes.
- [ ] TP-92 [T11] 5xx mid-sequence → stops; re-read shows torn-write reconcile violation.
- [ ] TP-93 [T11] Each later PATCH carries a fresh token (PATCH `version` or re-GET per F-9).
- [ ] TP-94 [T11] List fields (`tasks`, `decisions`, relations) written via whole-field `replace`.
- [ ] TP-95 [T11] Each relation kind written → read (T9) → same kind, stored `"[[id]]"`.
- [ ] TP-96 [T11] Empty `PendingChanges` → no HTTP call.
- [ ] TP-97 [T11] Flag/section text containing `\n## X` or `\n- **F-99** (...)` cannot create a heading or forge a flag bullet.

T12 — enforcement
- [ ] TP-100 [T12] Item-stage claim: only entry-state items without foreign live lease; lease `(actor, now + duration)`; no state change; one save.
- [ ] TP-101 [T12] `claim_next(role)` ≠ session role → `role-denied`, nothing written.
- [ ] TP-102 [T12] Task claim order: priority asc, unset last, then id, then task order; role with several stages tries definition order.
- [ ] TP-103 [T12] Result `{item, task, fileScope, leaseExpires}`; `task` null for item stages.
- [ ] TP-104 [T12] Re-claim (item or task stage) with own live or own expired unstolen lease → same unit, expiry refreshed, no second lease; parked held item not returned.
- [ ] TP-105 [T12] Own lease stolen → next claim gets a different ready unit or `no-ready-task`.
- [ ] TP-106 [T12] No ready task → `no-ready-task` listing every candidate + reasons; writer substitute `DidNotReceive`.
- [ ] TP-107 [T12] Save 412 on claim → `precondition-failed`, no retry, nothing assigned.
- [ ] TP-108 [T12] Submit failing schema + guard + lease → all reasons; zero saves.
- [ ] TP-109 [T12] Valid submit → one save: new state + record with `at` from `TimeProvider`.
- [ ] TP-110 [T12] Task submit → task at submit target, lease cleared, task transition record, same save; last task also fires `tasks-complete` in that save; non-last leaves item state.
- [ ] TP-111 [T12] Task submit with no held task → rejected, zero saves.
- [ ] TP-112 [T12] `raise_flag` succeeds in every state (incl. park, terminal) without a lease; no state/lease change.
- [ ] TP-113 [T12] `ask_decision` by lease holder from every stage state (item and task stage) → park + decision + transition, one save, leases unchanged; non-holder → `lease-held`; parked/terminal → `illegal-transition`; zero saves on reject.
- [ ] TP-114 [T12] Human `answer_decision` → answer/by/at, pre-ask state, transition record, one save, leases unchanged; holder's next `claim_next` returns the item; once its lease expires, another actor can claim it.
- [ ] TP-115 [T12] `answer_decision` as agent → `role-denied`; on non-parked item → `illegal-transition`; zero saves both.
- [ ] TP-116 [T12] No tool path can persist a state absent from the definition.
- [ ] TP-117 [T12] Accepted submit applies the output map in the same save (sections, activities, relations, tasks); review clean/findings → `get_derived_state` shows `reviewed`/`needs-revision`; rejected submit applies nothing.
- [ ] TP-118 [T12] Stage with `resolves: [review-pass]`: accepted submit resolves unresolved findings (task-scoped on task stage) in the same save; `needs-revision` clears; other kinds and other tasks untouched.
- [ ] TP-119 [T12] Blocking reconcile: `claim_next`, `submit`, `ask_decision` rejected with the reconcile violations, zero saves; `raise_flag`, `answer_decision` still accepted. Warning-only (`untracked-history`, malformed lease) blocks nothing; first transition on an untracked item → next read clean.

T13 — file scope (policy; hook verb tests in `T/Mcp/Cli/`)
- [ ] TP-120 [T13] Match → allow; no match → `out-of-scope`, message has path + every scope glob.
- [ ] TP-121 [T13] `../x`, `/etc/x`, `C:\x`, `C:x`, `\\srv\s\x`, `a/../../x` → `path-outside-root`; `a/./b/../c` → `a/c` then matched.
- [ ] TP-122 [T13] `\` → `/` before matching; `a//b` collapses.
- [ ] TP-123 [T13] Empty scope, no claim, other holder, own expired → `no-file-scope`.
- [ ] TP-124 [T13] Case mismatch → `out-of-scope`.
- [ ] TP-125 [T13] `IGlobMatcher` substitute never receives a path with `..`, `.`, `\` or a leading `/`.
- [ ] TP-126 [T13] Hook verb: allow → exit 0; out-of-scope, no claim (`no-file-scope`), store fault, any exception → exit 2 + reason on stderr. No test path yields any other exit code.
- [ ] TP-127 [T13] Hook verb resolves claimed task from live lease owner = `--actor`; actor holding >1 task lease → exit 2, not first-match.
- [ ] TP-128 [T13] Empty path, `.`, `/`, trailing `/`, NUL char → blocked.
- [ ] TP-129 [T13] Stdin: empty, malformed JSON, missing `tool_input.file_path` or `cwd` → exit 2.
- [ ] TP-130 [T13] Store slower than `HookOptions.Timeout` → exit 2 within timeout + bounded margin.
- [ ] TP-131 [T13] Root = nearest ancestor of `cwd` with `.git` dir, or `.git` file (worktree); cwd in subdir works; no `.git` ancestor → exit 2; root reached via a symlinked cwd relativizes against its realpath.
- [ ] TP-132 [T13] Symlinked file and symlinked dir inside repo → target outside → `path-outside-root`, exit 2; symlink to in-repo target → scope checked against the real target path; link chains resolved.
- [ ] TP-133 [T13] New file: parent realpathed; new nested dirs: deepest existing ancestor realpathed, rest appended; new file under a symlinked dir pointing outside → exit 2.
- [ ] TP-134 [T13] Relative `file_path` resolved against `cwd`; absolute inside root → relativized, allowed if in scope; absolute outside → exit 2. Symlink tests skip only when the OS denies link creation.

T14 — client samples
- [ ] TP-135 [T14] Every role entry (agent roles + `human`) passes `--role` + `--actor`; vault Write/Edit deny covers the vault path.
- [ ] TP-136 [T14] PreToolUse matcher covers every edit tool and runs `hook pre-tool-use --actor`; sample hook timeout > `HookOptions.Timeout` default.
- [ ] TP-137 [T14] README states the spawn-failure residual (review check, not automated).

T15 — integration (fake Obsidian handler)
- [ ] TP-140 [T15] Stale token: no write, note byte-identical.
- [ ] TP-141 [T15] Illegal transition rejected end to end, note unchanged.
- [ ] TP-142 [T15] Torn write → reconcile annotation on next read.
- [ ] TP-143 [T15] Agent role: `answer_decision` hidden and rejected.
- [ ] TP-144 [T15] Ask → answer returns to pre-ask state (from `in-review`).
- [ ] TP-145 [T15] Hook verb blocks out-of-scope, unclaimed and `..` edits (exit 2).
- [ ] TP-146 [T15] Two concurrent task claims → one lease; loser `precondition-failed`.
- [ ] TP-147 [T15] Human hand-sets `status: reviewed` → read returns `undeclared-state` reconcile; next submit rejected.
- [ ] TP-148 [T15] Claim, claim again, submit → same task twice, then released.

### Non-functional goals

Boundaries
- Lease `now == expires`; priority unset/tied; 0/1/many tasks, candidates, decisions, transitions; empty scope/section/spec/output map part.

Negative paths
- Every `ViolationCode` produced by at least one test; every rejecting path asserts zero saves (writer substitute `DidNotReceive`).

Idempotency / re-entry
- Re-claim → same unit, item or task (TP-104, TP-148).
- `answer_decision` twice → second `illegal-transition`. Replayed submit with old token → `precondition-failed`.
- `raise_flag` twice → two flags (not idempotent by design; pinned).
- Reads never write, including reconcile (reader-only paths assert no PATCH).

Concurrency (fake handler with versioned note, 412 on stale; `Task.WhenAll` + barrier, 100 iterations)
- Same-task claim race → exactly one lease.
- Different tasks, same item → one wins, other `precondition-failed` (per-note token).
- Steal vs owner renewal on expired lease → one owner.
- Submit vs human edit; `answer_decision` vs agent `ask_decision` → one write, other `precondition-failed`.
- No auto-retry anywhere (handler call count).

Fuzz (seeded-random xUnit theories, seed in test name; invariant: `Failed`/violation or bounded fault, never hang, crash, or partial result)
- YAML definition loader: key drop/dup, wrong types, deep nesting, anchor/alias expansion bomb, custom tags (`!!python/object`), BOM, tabs, CRLF, non-UTF-8, oversized file.
- Frontmatter/note parsing: missing or unterminated fence, `---` in body, duplicate keys, `lease`/`tasks` wrong shape, wikilink variants, bare ids, headings in code fences, setext and duplicate headings.
- Path normalization/glob: generated from {`a`, `.`, `..`, `/`, `\`, `:`, `C:`, `~`, `%2e%2e`, NUL, trailing dot/space, unicode dot lookalikes}. Invariant: result is `path-outside-root`, or a normalized path with no `.`/`..` segment, not rooted; allow ⇒ glob matches the normalized path. `%2e%2e` stays literal.
- Hook stdin: truncated/oversized JSON, wrong types, extra fields → exit 2 or a valid decision, never exit ≠ 0/2.

Reconcile of human edits (annotated on read, never auto-fixed, never persisted by a read)
- Status → undeclared value; status → declared but unreachable from last `to`; transitions hand-deleted; last `to` ≠ status; task status same set; decision answered/unanswered vs park mismatch; malformed lease.
- Out of scope (pinned): well-formed hand-edited `lease`.

## Tasks

- ⏸ T4 reopen and T5 revision paused pending typed-item redesign (Rev 6).

Abbreviations: `D` = `src/AgentWorkflow.Domain`, `A` =
`src/AgentWorkflow.Application`, `I` = `src/AgentWorkflow.Infrastructure`,
`M` = `src/AgentWorkflow.Mcp`, `T` = `tests/AgentWorkflow.Tests`.
- `scope:` gives each task's file-scope globs (expand the abbreviations to
  repo-relative paths).
- Every task also implicitly includes `*.csproj` package edits for its own
  project.

- **AGENTWF-US-001-T0**: Repo baseline (`global.json`,
  `Directory.Build.props`, `.gitignore`, CLAUDE.md layering rules).
  status: done. depends-on: []
- **AGENTWF-US-001-T1**: Scaffold (`.slnx`, 5 projects via `dotnet new`,
  references, test packages, layer fitness test, stdio host starts).
  status: done (cloud, DSL waived). depends-on: [[AGENTWF-US-001-T0]]
- **AGENTWF-US-001-T2**: Domain primitives. `D/Primitives/`: the value
  objects above (incl. `FileScope`), `Versioned<T>`, `Outcome<T>`,
  `Violation`, `ViolationCode`. status: done.
  scope: `D/Primitives/**`, `T/Domain/Primitives/**`.
  depends-on: [[AGENTWF-US-001-T1]]
  - review-pass (code-reviewer, 2026-09-25): clean. f97d6e3; build 0
    warnings, 231/231 tests. TP-01–TP-05 covered. Judgment calls accepted:
    ctor-throws + `Create` (trusted literals vs untrusted input);
    `NonBlankString` base (Domain has no packages, so no generator; one
    level, sealed leaves, record equality keeps types distinct); `IsCustom`
    (a `Custom` subtype would break value equality); no non-generic
    `Outcome` yet (YAGNI until T13). `FileScope`: no security flag; globs
    only match normalized in-root paths (T13 step 1), `..` rejected on
    both separators. Non-blocking notes:
    - `Outcome.Combine` silently skips a null element; add a throwing `default`.
    - `NonBlankString` ctor `protected` → `private protected` keeps the
      hierarchy inside Domain.
    - `IsCustom => !WellKnown.Contains(this)` is repeated in 4 types.
    - `Create` violation target is the type name; T9 mappers should pass
      the field path instead.
    - `FileScope.Create(null)` throws; the T9 mapper must map a missing
      `scope` to `FileScope.Empty`.
- **AGENTWF-US-001-T3**: `WorkItem` aggregate. `D/WorkItems/`: `WorkItem`,
  `Activity`, `Relation`, `Flag`, `PipelineTask` (status, `Lease`,
  `MalformedLease`, `FileScope`, deps); `WorkItem.MalformedLease` (F-20),
  `TransitionRecord`, `Decision`, `WorkItemChange` + subtypes.
  - Commands: `Claim`, `ClaimTask`, `ReleaseTask`, `ApplyTaskTransition`
    (records a task-scoped transition), `ApplyTransition`, `AppendActivity`,
    `ResolveActivity`, `RaiseFlag`, `AskDecision`, `AnswerDecision`,
    `ReplaceSection`, `SetRelations`, `UpsertTask`. Each records changes.
  - status: done (reopen reviewed clean). Reopened for: `WorkItem.Priority` (`int?`, ctor
    only, no command; F-22); `TaskDependency` + `PipelineTask.DependsOn`
    retyped (F-23).
  - scope: `D/WorkItems/**`, `T/Domain/WorkItems/**`.
  - depends-on: [[AGENTWF-US-001-T2]]
- **AGENTWF-US-001-T4**: `WorkflowDefinition` aggregate. `D/Workflows/`:
  `WorkflowDefinition`, `StateDefinition`, `StageDefinition` (+
  `WorkUnit`, task settings), `TaskStates`,
  `TransitionDefinition`, `TransitionTarget`, `GuardRef`, `SchemaRef`,
  `DerivedStateRule`, `OutputMap`, `initial`. `Create` checks invariants,
  including the park ask/answer rules, and synthesizes `ask` transitions.
  - status: backlog (reopened 2026-09-25; was done). Reopened for:
    - `StateDefinition.SatisfiesDependencies` (F-29).
    - Task status `satisfies-dependencies` flag + `IsSatisfying(status)`
      on `TaskStates` (F-29).
    - `TaskMove(from, to, roles)` + definition `TaskMoves` +
      `IsLegalMove(from, to, role)` (F-30).
    - Invariants: flag only on terminal; ≥1 flagged item state and task
      status; move checks; each task stage's entry → submit target is a
      move for its role.
  - Scope of reopen: `D/Workflows/**` only; no Policy edits (T5 revision).
  - scope: `D/Workflows/**`, `T/Domain/Workflows/**`.
  depends-on: [[AGENTWF-US-001-T2]]
- **AGENTWF-US-001-T5**: Policy + guards. `D/Policy/`: `WorkflowPolicy`
  (`PermittedTriggers`, `Evaluate` incl. `ReturnToOrigin`, `Reconcile` →
  `ReconcileReport`, `Derive`), `ViolationCode.MalformedLease` (F-20), `OutputApplier` (output
  map → commands), `TaskReadiness`, `AllTasksAtGuard`, `IGuard`, `GuardContext`, `StageOutput`, `IGuardResolver`,
  `SectionsPresentGuard`, `FieldsPresentGuard`. status: in-review
  (5ccd8c0). Revision for (after T4 reopen is done):
  - `TaskReadiness`: item/cross-item deps via `satisfies-dependencies`,
    drop "last task status"; unflagged terminal dep → `dependency-unmet`
    naming the state (F-29).
  - `Reconcile`: task steps checked against `TaskMoves` incl. record
    role; no-history task off first status → `untracked-history`
    warning (F-30).
  - `OutputApplier`: task status change via `tasks` upsert must be a
    declared move for the role → `illegal-transition` (F-30).
  scope: `D/Policy/**`, `T/Domain/Policy/**`,
  `D/Primitives/ViolationCode.cs`, `T/Domain/Primitives/KindTests.cs`.
  depends-on: [[AGENTWF-US-001-T3]], [[AGENTWF-US-001-T4]]
- **AGENTWF-US-001-T6**: Persistence ports. `D/Persistence/`: `IReader`,
  `IWriter`, `IWorkItemReader`, `ISpecification<T>` + node types +
  `IsSatisfiedBy`, `ProviderCapabilities`. status: done (revision reviewed clean).
  scope: `D/Persistence/**`, `T/Domain/Persistence/**`.
  depends-on: [[AGENTWF-US-001-T3]]
- **AGENTWF-US-001-T7**: Definition adapter. `I/Workflows/`:
  `YamlWorkflowDefinitionReader`, `workflow.schema.json` (incl. state
  and task-status `satisfies-dependencies`, `tasks.moves`; F-29, F-30),
  `WorkflowOptions`,
  `OutputSchemaGuard`, `GuardResolver`, `MermaidExporter`. Samples:
  `samples/kanban.workflow.yaml` (incl. the `human` answer transition),
  `samples/schemas/*.json`. status: backlog.
  scope: `I/Workflows/**`, `samples/*.yaml`, `samples/schemas/**`,
  `T/Infrastructure/Workflows/**`.
  depends-on: [[AGENTWF-US-001-T5]], [[AGENTWF-US-001-T6]]
- **AGENTWF-US-001-T8**: Obsidian transport. `I/Obsidian/`: `ObsidianClient`
  (document-map GET, search POST, PATCH), `ObsidianOptions`,
  `PatchInstruction`. 412 → `precondition-failed`. Fitness test: no
  `PUT /vault/` in `I/`. status: done (reopens reviewed clean incl. security). Reopened for:
  `GetNoteAsync(id) → Outcome<string>` (markdown GET; 404 → `not-found`;
  same id validation as the other calls; F-24); options validation
  (F-26: `ValidateOnStart`; reject `.`/`..` in `NotesFolder`; `http` only
  to loopback; positive finite `Timeout`); `CertificateThumbprint` option
  + pinned-cert handler factory (F-26).
  scope: `I/Obsidian/Transport/**`, `T/Infrastructure/Obsidian/Transport/**`,
  `T/Architecture/**`.
  depends-on: [[AGENTWF-US-001-T2]]
- **AGENTWF-US-001-T9**: Obsidian reader. `I/Obsidian/`:
  `ObsidianWorkItemReader`, `WorkItemNoteMapper` (layout above: prose →
  `references`, frontmatter `tasks`, `priority`, `TaskDependency`
  classification), `ObsidianReadingOptions` (`TaskIdPattern`),
  `JsonLogicTranslator`, capabilities. Reads version, then note. status: backlog.
  scope: `I/Obsidian/Reading/**`, `T/Infrastructure/Obsidian/Reading/**`.
  depends-on: [[AGENTWF-US-001-T6]], [[AGENTWF-US-001-T8]]
- **AGENTWF-US-001-T10**: Read path end to end. No write tools.
  status: backlog.
  - `A/`: `IActorContext`, read use cases (get, query, get-context,
    derived-state, permitted-actions), role → tools map.
  - `M/`: `ActorContext` (args), read tools, ListTools/CallTool filters,
    `Outcome` → tool-result mapper, DI composition.
  - scope: `A/**`, `M/**`, `T/Application/**`, `T/Mcp/**`.
  - depends-on: [[AGENTWF-US-001-T5]], [[AGENTWF-US-001-T7]],
    [[AGENTWF-US-001-T9]]
- **AGENTWF-US-001-T11**: Obsidian writer. `I/Obsidian/`:
  `ObsidianWorkItemWriter` (ordered change → PATCH; token chaining or re-GET
  per F-9). Gate: F-9 verified first. status: backlog.
  scope: `I/Obsidian/Writing/**`, `T/Infrastructure/Obsidian/Writing/**`.
  depends-on: [[AGENTWF-US-001-T9]]
- **AGENTWF-US-001-T12**: Enforcement. status: backlog.
  - `A/Enforcement/`: `ClaimNext` (item + task modes, re-entry), `Submit`
    (+ task submit, `tasks-complete`, output map; task move legality,
    F-30; blocking reconcile → reject), `RaiseFlag`, `AskDecision`,
    `AnswerDecision` use cases (inject `TimeProvider`).
  - `M/Tools/Enforcement/`: the matching tools.
  - scope: `A/Enforcement/**`, `M/Tools/Enforcement/**`,
    `T/Application/Enforcement/**`.
  - depends-on: [[AGENTWF-US-001-T10]], [[AGENTWF-US-001-T11]]
- **AGENTWF-US-001-T13**: File scope. status: backlog.
  - `D/FileScope/`: `FileScopePolicy`, `IGlobMatcher`.
  - `I/FileScope/GlobMatcher` (FileSystemGlobbing).
  - `A/FileScope/CheckFileScope`.
  - `M/`: `check_file_scope` tool; `hook pre-tool-use` verb (stdin JSON,
    repo root, realpath, timeout, exit 0/2 only), `HookOptions`.
  - Tests (`T/Mcp/Cli/`): hook-verb exits for allow, block, exception and
    timeout; symlink (file and dir) out of repo → block; worktree `.git`
    file; new file resolves via its parent. Symlink tests create links in
    a temp dir and skip only when the OS denies link creation.
  - scope: `D/FileScope/**`, `I/FileScope/**`, `A/FileScope/**`,
    `M/Tools/FileScope/**`, `M/Cli/**`, `M/Program.cs`,
    `T/**/FileScope/**`, `T/Mcp/Cli/**`.
  - depends-on: [[AGENTWF-US-001-T10]]
- **AGENTWF-US-001-T14**: Client samples under `samples/claude-code/`:
  per-role `.mcp.json` entries (agent roles + `human`), vault Write/Edit
  deny, and a PreToolUse entry invoking `hook pre-tool-use`. README notes
  the spawn-failure residual. Test: `T/Samples/` parses the sample JSON
  (every role has `--role`/`--actor`; the hook matcher covers the edit
  tools; the deny covers the vault). Gate: F-10 verified. status: backlog.
  scope: `samples/claude-code/**`, `T/Samples/**`.
  depends-on: [[AGENTWF-US-001-T12]], [[AGENTWF-US-001-T13]]
- **AGENTWF-US-001-T15**: Integration tests (fake Obsidian handler).
  status: backlog.
  - Stale token neither writes nor corrupts.
  - Illegal transition is rejected end to end.
  - Torn write → reconcile annotation.
  - Role filter hides and rejects `answer_decision` for agents.
  - Ask → answer returns to the pre-ask state.
  - The CLI verb blocks out-of-scope and unclaimed edits.
  - Two concurrent task claims → one lease, loser `precondition-failed`.
  - scope: `T/Integration/**`.
  - depends-on: [[AGENTWF-US-001-T12]], [[AGENTWF-US-001-T13]]

## Flags

- **F-1** (resolved, business-analyst, design-gap): canonical-relation
  round-trip is unverified against a second backend. The tradeoff is
  accepted; the first non-Obsidian adapter is a design revisit.
- **F-2** (resolved, business-analyst, design-gap): capability overstatement
  risk. The supported JsonLogic predicates are enumerated; multi-hop and
  aggregation are unsupported.
- **F-3** (open, user, undocumented-pattern): the ArchitectureDSL-first rule
  applies to local builds. It is waived for cloud sessions (user decision
  2026-09-25), since the adl CLI isn't available there. Cloud-built
  structure has no per-element DSL flags; re-run the DSL locally if wanted.
- **F-5** (resolved, dev, build-failure): the local T0 ADL scaffold
  succeeded, and the versionless `PackageReference` gap was logged upstream.
  T1 was regenerated in cloud.
- **F-6** (open, business-analyst, design-gap): external design drafts in
  another repo are not yet reconciled. Out of reach for cloud sessions.
- **F-7** (resolved, architect, design-gap): architect pass done.
  - Confirmed: generic `IWriter` + change set; ports; `WorkflowPolicy` in
    Domain.
  - Amended: commit-last PATCH ordering + torn-write reconcile (safe with or
    without atomic writes); derived states as definition rules; sync
    `IGuard` + `IGuardResolver`, with the schema guard in Infrastructure
    behind `SchemaRef`; `Outcome`/`Violation` results; lease expiry governs
    stealing only; decisions stored on the item, with the queue as a query;
    role tools via ModelContextProtocol ListTools/CallTool filters; the
    activity/transition frontmatter layout decided; tasks re-cut to T2–T15.
- **F-8** (resolved, user, design-gap): rename `PipelineWorkItem` →
  `WorkItem`. Accepted 2026-09-25.
- **F-9** (open, dev, design-gap): gate before T11, verified against the live
  plugin.
  - Does a PATCH response carry the new `version`?
  - Does frontmatter `append` work on a list field?
  - Does frontmatter `replace` work with an object value, and with an
    object list (`tasks`)?
  - Does `/search/` JsonLogic support `some` over object lists (held task
    claim)? If not, narrow the query by state and filter in memory, inside
    the use case only.
  - If there's no version, the writer re-GETs between PATCHes. Domain is
    unaffected either way.
- **F-10** (open, dev, design-gap): unverified whether Claude Code subagents
  can each be scoped to a different MCP server entry. Gate before T14.
- **F-11** (resolved, business-analyst, scope-question): human-only
  `answer_decision` writes the answer onto the decision entry and returns
  the item to its pre-ask state (user 2026-09-25); UC + ACs added.
- **F-12** (resolved, business-analyst, scope-question): kept; UC + ACs
  added. No declared scope/no claimed task/server error → block (fail
  closed; safer-option product call, user may relax to allow).
- **F-13** (resolved, business-analyst, scope-question): DSL-deviation UC
  moved to item-specific DoD delta (local builds only, F-3).
- **F-14** (resolved, business-analyst, scope-question): task-claiming UC +
  "Task claiming" ACs added (readiness per dev.md dependency-claim rule, one
  task per agent, lease/steal, claim result, `no-ready-task`); tool shape
  left to architect.
- **F-15** (resolved, qa, goal-deviation): the stage output map
  (`activities`, `resolves`, `relations`, `tasks`) is applied on accepted
  submits (T4, T5, T12).
- **F-16** (resolved, qa, goal-deviation): `ask` is synthesized from
  every stage state, needs the lease, and isn't allowed when parked or
  terminal. Leases persist across park; item re-claim returns the held
  item. Lease-holder-only confirmed by user 2026-09-25.
- **F-17** (resolved, qa, goal-deviation): reconcile covers task
  status, decisions and malformed leases, with blocking/warning severity.
  `untracked-history` is a non-blocking warning. Well-formed lease edits
  are out of scope.
- **F-18** (resolved, qa, goal-deviation): the hook is the
  `hook pre-tool-use` verb: realpath + root check client-side, exit 2 on
  any failure, tested in T13. T14 tests the sample config; the
  spawn-failure residual is documented.
- **F-19** (resolved, qa, data-discrepancy): Technical Direction › File scope
  says the hook relativizes against `git rev-parse --show-toplevel`; the
  F-18 bullet below it says nearest `.git` ancestor + realpath. Test plan
  pins the latter (TP-131). Resolved: stale line replaced.
- **F-20** (resolved, dev, design-gap): no severity on `Violation`;
  `Reconcile` → `ReconcileReport(Blocking, Warnings)`; code `malformed-lease`
  added in T5 (T2 not reopened); raw value via `MalformedLease` (T3, T9).
- **F-21** (resolved, dev, design-gap): no human-role list for `answer`;
  T4 infers agent roles = roles owning a stage. User kept inference
  2026-09-25.
- **F-22** (resolved, dev, design-gap): `WorkItem.Priority` `int?`, read-only, T3 reopened; T9 maps frontmatter `priority`.
- **F-23** (resolved, dev, design-gap): typed `TaskDependency(Item, Task?)` in T3 (reopened); T9 classifies via same-note ids + `TaskIdPattern`.
- **F-24** (resolved, dev, design-gap): T8 reopened for `GetNoteAsync` (markdown GET); T9 scope unchanged; version GET first.
- **F-25** (resolved, dev, data-discrepancy): TP-61 now says `ifMatch` in the JSON body; Technical Direction already did.
- **F-26** (resolved, security-reviewer, security-concern): plugin HTTPS
  uses a self-signed cert. User decision 2026-09-25: pin
  `ObsidianOptions.CertificateThumbprint`; never disable validation
  (`DangerousAcceptAnyServerCertificateValidator` forbidden). Options
  validation lows folded into T8 reopen. T10 composition sets
  `HttpClient.Timeout = InfiniteTimeSpan` (client enforces its own).
- **F-27** (open, code-reviewer, design-gap): review notes for later tasks.
  T11: coalesce consecutive `TaskUpserted` per task id (last wins).
  T12/Mcp: reject blank flag/decision text as values before domain
  commands (they throw). T9: re-validate `SearchHit.Filename` via id
  guard; JsonLogic translator owns injection safety. T7: `StateKind` has
  no parse factory. `ValueList<T>` equality duplicated 3× (FileScope,
  Outcome, ValueList) → move to Primitives; needs a task owner.
- **F-28** (resolved, security-reviewer, security-concern): pin set →
  only the pinned leaf (SHA-256) is accepted, even when a CA-trusted cert
  is presented (blocks corp/local-root MITM); pin unset → normal
  validation. User decision 2026-09-25. T8 reopened: flip the callback;
  fitness test allows cert-validation callbacks only in
  `PinnedCertificateHandlerFactory`; `NotesFolder` rejects control chars
  and trailing-dot/space segments.
- **F-29** (resolved, dev, design-gap): dependency satisfaction declared
  in the definition (`satisfies-dependencies` on terminal states and task
  statuses); obsolete/cancelled deps keep dependents blocked. User
  decision 2026-09-25. T4 reopened, T5 revision, T7 schema.
- **F-30** (resolved, dev, design-gap): task settings declare legal
  `TaskMove(from, to, roles)`; submit and reconcile enforce them. User
  decision 2026-09-25. T4 reopened, T5 revision, T7 schema, T12 submit.
- **F-31** (superseded, architect, design-gap): no tool path moved a task
  `in-review → done`. Superseded 2026-09-25 by Rev 6: tasks are typed items
  with their own workflow.
- **F-32** (open, business-analyst, scope-question): existing vault items
  (incl. this one) embed tasks and flags. Options: (a) one-off migration to
  child notes; (b) adapter reads embedded entries as child items; (c) legacy
  items read-only, write tools reject them.
- **F-33** (open, business-analyst, scope-question): parent enters a
  terminal non-satisfying state (obsolete/cancelled) with open children.
  Options: (a) gate only: parent can't go terminal until children are
  (expressible with gate rules, no new mechanism); (b) declared cascade moves
  open children in the same operation; (c) allow, reconcile flags orphans.
