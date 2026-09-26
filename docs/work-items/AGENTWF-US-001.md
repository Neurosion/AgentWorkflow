---
id: AGENTWF-US-001
title: Build C# stdio MCP workflow-enforcement server over normalized work-item stores
status: needs-revision
owner: ""
blocked: "no"
tags:
  - work-item
repo: AgentWorkflow
supersedes: "[[WI-075]]"
---

# AGENTWF-US-001 - Build C# stdio MCP workflow-enforcement server over normalized work-item stores

Rev 6 (2026-09-25): scope change (user): definition-declared item types,
hierarchy, rollups, configurable finding modeling. Architected: Technical
Direction and Tasks redone; Test Plan pending qa redo. qa goal-alignment
2026-09-26: failed (F-36, F-37); F-38, F-39 non-blocking.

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
  declares (sample: task only while story `in-progress`); and every
  `depends-on` edge of it and of its ancestors is satisfied (F-29, F-34).
- Given a definition, then each type declares two state lists:
  dependency-satisfying and sibling-satisfying (sample task: `done`;
  `in-review`, `done`).
- Given a `depends-on` edge from item A to item B, when readiness is
  evaluated, then: if A and B share the same parent, it is satisfied iff B
  is in a state B's type declares sibling-satisfying; otherwise
  (different parents, or either has none) it is satisfied iff B is in a
  state B's type declares dependency-satisfying. No edge is tested against
  both lists.
- Given the sample definition, stories S and S2 `in-progress`, S's tasks
  T1, T2 and S2's task T3, T2 and T3 otherwise ready, each `depends-on`
  T1: when T1 is `in-review`, then T2 is ready and T3 is not (unmet reason
  names T1 + `in-review`); when T1 is `done`, then both are ready.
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
- Given an edit to an existing item, when written, then it is a
  token-checked partial update; no write ever replaces a whole note.
- Given a create for an id that already exists, when written, then it
  fails `already-exists` and the existing note is unchanged (no overwrite,
  no append).
- Given any delete, then it targets only a temp note the server itself
  created; item notes are never deleted.
- Given the Obsidian adapter, then (fitness test) it never sends `PUT`;
  edits are `PATCH` with `targetType`/`target`/`operation` and a real
  `ifMatch`; `POST`/`MOVE` occur only in create; `DELETE` only on temp paths.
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

Rev 6 (typed items). Unchanged from Rev 5: stack, `Outcome`/`Violation`,
generic `IReader`/`IWriter`, change set → PATCH, leases, reconcile,
ask/answer, per-role tools, fail-closed file scope, pinned TLS, no
server-held state.

### Goal

- One aggregate for every item. The definition declares types, per-type
  state machines, parent→child pairs and rollups. Code names no "task",
  "finding" or "flag".
- One item = one note = one token, children included. Operations spanning
  notes are ordered so a partial failure shows on read and never loses data.

### Stack

- `net10.0`, `TreatWarningsAsErrors`, shared props in `Directory.Build.props`;
  `AgentWorkflow.slnx`.
- Mcp host from `dotnet new mcpserver -t local` (stdio, `ModelContextProtocol`).
- Tests: xUnit v3 (Microsoft.Testing.Platform), Shouldly, NSubstitute,
  AutoFixture + `AutoFixture.Xunit3`. No `AutoFixture.AutoNSubstitute`: 4.18.1
  caps NSubstitute < 6 (NU1608).
- `global.json`: SDK `10.0.100`, `rollForward: latestFeature`.
- Mcp is self-contained on publish only (NETSDK1151).
- Infrastructure packages via `dotnet add` by the task needing them:
  YamlDotNet, JsonSchema.Net (medium confidence best-maintained; swap is
  adapter-local), `Microsoft.Extensions.FileSystemGlobbing`.
- Clock: `TimeProvider` in Application; Domain takes `DateTimeOffset now`.
- Aspire deferred (user, 2026-09-25) until the first non-stdio service.

### Definition model (`D/Workflows/`)

```yaml
flag-type: flag
finding-type: finding            # default for review stages
types:
  story:
    initial: backlog
    states: [backlog, defined, ..., in-progress, in-review,
             {name: done, kind: terminal, satisfies-dependencies: true},
             {name: obsolete, kind: terminal}, {name: cancelled, kind: terminal},
             {name: awaiting-human, kind: park}]
    transitions: [...]           # from, to, trigger, roles, when, guards
    stages:
      - {state: in-review, role: code-reviewer, review: {feedback: child-items}}
  task:
    id-suffix: T
    file-scope: true
    initial: backlog
    states: [backlog, {name: in-review, satisfies-siblings: true},
             {name: done, kind: terminal, satisfies-dependencies: true,
              satisfies-siblings: true}, ...]
    stages:
      - {state: backlog, role: dev, parent-states: in-progress,
         parent-projection: [Technical Direction, Test Plan]}
      - {state: in-review, role: code-reviewer,
         review: {feedback: activity-records}}
  finding: {id-suffix: R, ...}
  flag: {id-suffix: F, ...}
children:
  - {parent: story, child: [task, finding]}
  - {parent: task, child: finding}
  - {parent: "*", child: flag}
rollups:
  gates:
    - {parent: story, to: done, child: task, all-in: done}
    - {parent: story, to: done, child: finding, none-in: [open, fixed]}
    - {parent: story, to: [obsolete, cancelled], child: [task, finding],
       all-in: [done, obsolete, cancelled, verified, wont-fix]}   # F-33
    - {parent: story, to: test-planned, child: task, all-in: backlog, min: 1}
  advances:
    - {child: task, states: done, parent: story, trigger: tasks-complete}
```

Parts
- `ItemTypeDefinition(Name, IdSuffix?, Initial, States, Transitions, Stages,
  DerivedRules, HasFileScope)`. `Park` = its single park state.
- `StateDefinition(Name, Kind, SatisfiesDependencies, SatisfiesSiblings)`.
  `Kind` stays the closed `StateKind`.
- `TransitionDefinition`, `TransitionTarget`, `GuardRef`, `SchemaRef`,
  `OutputMatch`: unchanged, scoped to one type. `ask` is synthesized per
  stage state → that type's park.
- `StageDefinition(State, Role, LeaseDuration, Projection, ParentProjection,
  ParentStates, OutputSchema, Output, Review?)`. The stage state is the
  claim entry state for its type. `WorkUnit`, `TaskSettings`, `TaskStates`
  deleted: every type's stage is claimable the same way.
- `OutputMap(Sections, Activities, Resolves, Relations, Children)`;
  `Children: ItemTypeName[]` replaces the `tasks` bool.
- `ReviewSettings(ActivityKind, FeedbackMode)`. `FeedbackMode` (closed VO):
  `ChildItems(findingType)` | `ActivityRecords`. `review:` without
  `feedback` → `ChildItems(def.FindingType)`. Activity kind default
  `review-pass`.
- `ChildRule(Parent, Child)`. `parent: "*"` expands to every type at load,
  so flags may sit under flags and findings too.
- `GateRule(ParentType, To, ChildType, Quantifier, States, Min = 0)`.
  `Quantifier` (closed VO): `all-in` | `any-in` | `none-in`. Gates count
  direct committed children only; `Min` blocks the vacuous pass (sample: a
  story can't leave `architected` without tasks).
- `AdvanceRule(ChildType, States, ParentType, Trigger)`. Fires only when
  ≥ 1 child of the type exists and all are in `States`.
- `DerivedStateRule(Name, State, Conditions)`: holds iff every condition
  holds; several rules sharing a name are OR'd. `DerivedCondition` =
  `Activity(kind, outcome, unresolvedOnly)` (latest of that kind) |
  `Children(type, Quantifier, states)`. Sample: `reviewed` = in-review ∧
  latest review-pass clean ∧ findings none-in open; `needs-revision` =
  findings any-in open, or latest review-pass `findings` unresolved.
- Reserved names: triggers `ask`, `answer`; role `rollup` (fires advance
  rules).
- Schema shape (schema-design specialty): scalar-or-list union for `child`,
  `to`, `states`, `all-in`/`any-in`/`none-in`, `parent-states`; review
  fields nested under `review:`; an invalid definition fails load (no
  clamp).

Load invariants (`Create` returns all at once)
- ≥ 1 type; names unique. Per type: states unique, `initial` declared;
  every transition/stage/derived reference is one of its own states
  (another type's state → `undeclared-state`, message names the type).
- A type with a stage has exactly one park; park ask/answer rules as Rev 5,
  per type; no agent role on `answer` (F-21 inference: agent roles = stage
  owners).
- `satisfies-dependencies` only on terminal states, ≥ 1 in the definition.
  `satisfies-siblings` on any non-park state.
- Child rules name declared types. The flag type is an allowed child of
  every type. `ChildItems(t)` and every `Output.Children` type are allowed
  under the stage's type. Every type that can be a child has a unique
  `id-suffix`. `ParentStates` are states of a type allowed as parent.
- Rollups: types and states declared in the right type; the pair is
  allowed; each advance trigger has ≥ 1 transition on the parent type
  whose roles include `rollup`; no stage role is `rollup`; `Min ≥ 0`.
- Derived rules: states/types declared; activity kinds emitted by some
  stage (Rev 5 rule).
- Output relations never `references`, `parent` or `child`.

### Work item model (`D/WorkItems/`)

- `WorkItem`: id, title, `Type` (`ItemTypeName`), `Parent` (`WorkItemId?`,
  set at creation, no command), state, lease, `MalformedLease`, `Priority`
  (F-22), tags, relations, `Scope` (`FileScope`), `Origin?`, sections,
  activities, transitions, decisions, `PendingChanges`.
- `Origin(OperationId Op, StateName Stage)`: child created by a stage
  submit. The creating submit's transition record on the parent carries
  the same `Op`; that record is the commit marker.
- `TransitionRecord {from, to, role, actor, at, op?}`.
- `Activity {kind, outcome, note, actor, at, resolvedAt, findings}`;
  `FindingRecord(Title, Text)` for `activity-records` mode.
- Commands: `Claim`, `Release`, `ApplyTransition(.., op?)`,
  `AppendActivity`, `ResolveActivity`, `AskDecision`, `AnswerDecision`,
  `ReplaceSection`, `SetRelations` (rejects `references`, `parent`,
  `child`), `Retitle`, `SetScope`.
- `WorkItem.Create(id, type, title, initial, parent, origin?, scope,
  relations, sections)` records one `Created` change: the only change that
  carries a whole note, because the note doesn't exist yet.
- Dependencies are plain `depends-on` item ids. A target sharing the
  item's parent is a sibling dependency; any other is an item dependency.
- Deleted: `PipelineTask`, `Flag`, `TaskDependency`, `TaskId`, task/flag
  commands and changes, `TransitionRecord.Task`, `Activity.Task`.

### Policy (`D/Policy/`)

- Every lookup goes through `def.TypeOf(item.Type)`; missing or undeclared
  type → `undeclared-type`.
- `ItemContext(Item, Parent?, Ancestors, Children)`: pre-fetched by the use
  case, so policy stays sync and pure. `GuardContext` carries it.
- `Evaluate(def, ctx, actor, trigger, output, now)`: role, lease, `when`,
  gate rules for the target, then guards; accumulates. A gate miss is
  `rollup-blocked`, one per offending child (target = child id, message =
  child state + rule), or one naming `Min`.
- `EvaluateAdvance(def, parentCtx, now) → TriggerName?`: role `rollup`,
  lease skipped; gates and guards still apply.
- `PermittedTriggers`: unchanged semantics, type-scoped.
- `Readiness.Check(def, stage, ctx, deps, actor, now) → Violation[]`
  (replaces `TaskReadiness`): state = stage state; no foreign live lease;
  parent state ∈ `ParentStates` when declared; each non-sibling
  `depends-on` of the item and its ancestors is at a
  `satisfies-dependencies` state of its own type; each sibling dependency
  is at a `satisfies-siblings` state (F-34); a missing dep is unmet; an
  unflagged terminal dep → `dependency-unmet` naming the state; a blocking
  reconcile makes it not ready.
- `Reconcile(def, ctx) → ReconcileReport`:
  - Blocking: `undeclared-type`; `undeclared-state` (not in its type);
    `unreachable-state` (last `to` ≠ state; undeclared step; chain break
    `records[i].From ≠ records[i-1].To`; park/decision mismatch);
    `illegal-child` (parent missing, pair not allowed, >1 parent value);
    `hierarchy-cycle` (ancestor walk revisits, or exceeds
    `HierarchyOptions.MaxDepth`); `rollup-blocked` (persisted state
    violates a gate on its type/state); `uncommitted-child` (stage origin
    whose `Op` is on no parent record).
  - Warnings: `untracked-history`, `malformed-lease`, `unfired-rollup`
    (advance condition holds and the parent is in a state its trigger
    leaves), plus store warnings (`legacy-format`, `migration-incomplete`).
  - Blocking rejects every write except `raise_flag` and
    `answer_decision`. Never persisted by a read; never auto-repaired.
- `OutputApplier.Apply(...) → Outcome<SubmitPlan>`: `SubmitPlan(Item,
  NewChildren, UpdatedChildren)`; validates everything first, zero effects
  on failure.
  - `children: {<type>: [{id?, title, scope?, depends-on?, sections?}]}`:
    no/unknown id → new child (id from `ChildIds`); known id → update only
    if its `Origin.Stage` is this stage and it's in its type's initial
    state, else `rejected`. Type not in `Output.Children` →
    `schema-invalid`.
  - Review stages: `outcome` + `findings`. `findings` with none, or `clean`
    with some → `schema-invalid`. Appends the review activity;
    `ChildItems` → finding children; `ActivityRecords` →
    `Activity.Findings`.
  - Wire keys (`activities`, `relations`, `children`, `outcome`,
    `findings`, `kind`, `note`, `id`, `title`, `scope`, `depends-on`,
    `sections`) are consts in one `OutputKeys` (T5 review).
- `Derive(def, ctx)`: evaluates rule conditions incl. children.
- `ChildIds.Next(parent, suffix, existing) → <parent>-<suffix><n>`, n =
  max existing + 1 (committed, uncommitted and legacy); never reused.
- Guards: `sections-present`, `fields-present` kept; `all-tasks-at`
  deleted (gates + advances replace it).

### Operations (Application)

Single note (claim, ask, answer, raise_flag, submit without children): one
read → policy → one save, as Rev 5.

Several notes (submit creating/updating children; rollups):
1. Read item + `ItemContext` (item token t0); policy + applier → plan;
   `OperationId` from `IOperationIdSource` (injected; deterministic in
   tests).
2. Save new children (`expected: null` = create-if-absent) and updated
   children (their own tokens), each carrying `Origin(op, stage)`.
3. Save the item with t0: state, sections, activities and the record with
   `op` = commit. 412 → new children stay uncommitted: blocking on
   themselves, ignored by gates, ids never reused; the result lists them.
4. After commit: re-read the item's parent and siblings, `EvaluateAdvance`,
   save the parent with its fresh token. 412 or rejection → the child write
   stands; the parent's reconcile shows `unfired-rollup`.
- Re-reading after commit means the later of two concurrent sibling
  commits sees both, so a race can't lose the fire; a double fire loses on
  the parent token.
- Not atomic across notes (BA constraint); no auto-retry anywhere.

`raise_flag(item, category, text)`: read children ids → `ChildIds` →
create the flag child (no `Origin`; self-committed). The item isn't
written. Id collision → `precondition-failed`.

`claim_next(role)` (role = session role, else `role-denied`):
1. Held: query `owner == actor` → an item in a stage state of the role →
   return it and renew (own expired, unstolen counts).
2. Candidates per stage, definition order: query `type == T ∧ status ==
   stage.State`; load context + deps; `Readiness.Check`.
3. Order: top-level items by own `priority`; children by parent `priority`
   (unset last), then natural child-id order.
4. Lease the first ready one in one token-checked save; loser →
   `precondition-failed`. Sibling claims don't collide (own notes).
5. None → `no-ready-task` with every candidate's violations; nothing
   written.
- Result `{item, type, parent, fileScope?, leaseExpires}`.
- Accepted submit releases the lease in the commit save.

`ask_decision` / `answer_decision`: Rev 5 rules, on the item's own type
park; only that item is parked.

### Persistence ports (`D/Persistence/`)

```csharp
public interface IWriter<TId, TAggregate>
{
    // expected null = create-if-absent; the id exists → already-exists (F-35).
    Task<Outcome<ConcurrencyToken>> SaveAsync(TAggregate aggregate, ConcurrencyToken? expected, CancellationToken ct);
}
```

- `IReader`, `IWorkItemReader.GetSectionsAsync`, `ISpecification<T>`,
  `ProviderCapabilities.Check`: unchanged.
- `WorkItemFields` + `Type`, `Parent`. `ChildOf(id)` = `FieldEquals(Parent,
  id)`. `RelationTo` covers stored kinds only; `parent`/`child` →
  `not-supported`.
- `Versioned<T>(Value, Token, StoreReport)`: adapter read annotations
  (legacy). `ReconcileReport` moves to Primitives.
- Multi-hop (ancestors, descendants) and aggregation stay
  `not-supported`. Use cases walk parents by `GetAsync` up to `MaxDepth`
  and count children in memory.

### Obsidian layout

- One note per item, flat in `NotesFolder`, `<id>.md`. Id → path mapping
  and id validation unchanged.
- Child id `<parent-id>-<suffix><n>` (sample `T`, `R`, `F`), e.g.
  `AGENTWF-US-001-T16`. Legacy task and flag ids already follow this, so
  existing links survive migration.
- Frontmatter: `type`, `parent: "[[id]]"`, `status`, `title`, `lease:
  {owner, expires}`, `priority`, `scope: [globs]`, `origin: {op, stage}`,
  one `"[[id]]"` list per stored relation kind, `activities: [{kind,
  outcome, note, actor, at, resolved-at, findings}]`, `transitions:
  [{from, to, role, actor, at, op}]`, `decisions: [..]`, `tags`.
- Body: sections by heading. The typed format has no `## Tasks` or
  `## Flags`; Obsidian backlinks list children.
- `references` (prose) and `child` (children's `parent`) are derived on
  read, never persisted.
- `priority` missing or non-integer → `null` (sorted last; no violation).
- Update: one PATCH per change; order sections, activities, relations,
  decisions, lease, transitions, `status` last (commit marker within a
  note). First PATCH carries `expected`; 412 → nothing written. Token
  chaining per F-9.
- Create (F-35): `POST /vault/<TempFolder>/<utc-ticks>-<guid>.md` with the
  rendered note, then `MOVE` it to `<NotesFolder>/<id>.md` (`Destination`
  header, overwrite false). Create-if-absent; the note appears complete in
  one step. 409 → `DELETE` the temp note, `already-exists`. Other MOVE
  failure → best-effort temp `DELETE`, fault.
- Temp notes: `ObsidianOptions.TempFolder` (default `.agentworkflow/tmp`;
  validator rejects it inside `NotesFolder`), `TempNoteMaxAge`,
  `TempSweepInterval`. Sweep runs before the first create per process and
  then at most once per interval: list `TempFolder`, `DELETE` entries whose
  name ticks are older than `TempNoteMaxAge`; 404 ignored. Reads and
  queries drop anything outside `NotesFolder`.
- Query: `type`, `parent`, `status`, `owner` are frontmatter scalars →
  JsonLogic `==`/`in`. Supported set otherwise unchanged (FieldEquals,
  FieldIn, TagContains, And/Or/Not, SectionMatches, single-hop RelationTo).

### Legacy format (F-32)

Read (T9)
- Legacy note = no `type` frontmatter.
- Item type from `LegacyReadingOptions.TypeByIdPattern` (id regex → type,
  e.g. `-US-` → story). No match → `undeclared-type` blocking.
- `## Tasks` bullets `- **<id>**: <title> … status: <s> … depends-on:
  [[..]] … scope: `..`` → children of `LegacyReadingOptions.TaskType`;
  `## Flags` bullets `- **F-N** (status, raised-by, category[, task]):
  summary` → children of the flag type, id `<parent>-F<N>`. The whole
  bullet is kept verbatim as the child's `## Description`. No history →
  `untracked-history`.
- Embedded children carry the parent note's token.
- Unparseable bullet → blocking `legacy-unparseable` on the parent (reads
  work; writes are rejected until a human fixes the bullet). Never guessed.
- Store warning `legacy-format` on the parent.
- Children of a legacy note = embedded ∪ notes whose `parent` is it. Same
  id in both → embedded wins + `migration-incomplete` warning.
- Query: search hits ∪ embedded children of legacy notes (found by a
  `type`-missing search), filtered in memory with `IsSatisfiedBy`. Cost
  shrinks as items convert.

Micro-migration on write (T16): `MigratingWorkItemWriter` decorates the
writer. Any save to a legacy note or one of its embedded children:
1. GET version; ≠ expected → `precondition-failed`, nothing written.
2. Each embedded child: `CreateNoteAsync`. `already-exists` → read it;
   equal → skip; differs → token-checked PATCH to match the embedded entry (the
   embedded entry is truth until step 4 commits).
3. Verify-read every child note against its embedded entry.
4. Parent (ifMatch = expected): replace `## Tasks`/`## Flags` with
   `- [[<child-id>]]` link lists, then set `type` last = commit marker.
5. Apply the original change set to the parent (fresh token) or to the
   child's new note.
- Embedded data is removed only after every child note is verified. A
  failure before step 4 leaves the parent legacy and intact; between the
  two step-4 PATCHes the child notes are already readable via the union.
  Re-running is idempotent.
- Only the touched item and its embedded children convert; no vault
  sweep. Undecorated, the T11 writer rejects legacy saves with
  `legacy-format`.

### Enforcement layers

1. No other write paths: pipeline agents get no obsidian MCP and a
   Write/Edit deny on the vault path (T14 sample).
2. Every mutation passes `WorkflowPolicy`; rejections carry every reason.
3. Role-scoped tools, one server entry per role (`--role dev`), via
   `WithRequestFilters(b => b.AddListToolsFilter(..).AddCallToolFilter(..))`
   (ModelContextProtocol 2.1.0). Role → tools from the definition:
   `claim_next` if the role owns a stage of any type; `submit` if it is on
   any declared transition (`rollup` excluded); `check_file_scope` if it
   owns a stage on a file-scoped type; read tools, `raise_flag`,
   `ask_decision` for agent roles; `answer_decision` for `answer` roles.
   CallTool rejects the same set. Per-subagent scoping: F-10.
4. Hooks: PreToolUse on edit tools runs `hook pre-tool-use`, fail closed.
5. Reconcile on read: annotated, never trusted silently.

### File scope

- Types with `file-scope: true` carry `scope` globs (repo-relative).
- `FileScopePolicy.Check(def, item, actor, now, relativePath)` (Domain,
  pure): normalize (`\` → `/`, collapse `.`/`..`; rooted, drive-qualified
  or escaping → `path-outside-root`); `no-file-scope` if the type has no
  scope, the scope is empty, or the actor's lease isn't own and live;
  no glob match → `out-of-scope` naming path + scope.
- `IGlobMatcher` (Domain port; `FileSystemGlobbing` in Infrastructure),
  ordinal case-sensitive.
- Entry points: MCP `check_file_scope(item, path)`; CLI verb
  `hook pre-tool-use --actor <id>` resolves the claimed item (the actor's
  live lease on a file-scoped item; > 1 → block).
- Client side (F-18): root = nearest `.git` ancestor (dir or file) of the
  realpath'd `cwd`; realpath the target (parent for new files); outside →
  `path-outside-root`; symlinks leaving the repo blocked.
- Fail closed: exit 2 on every non-allow outcome incl. exceptions and
  `HookOptions.Timeout`; never another non-zero code. Spawn failure is the
  harness's residual (T14 README).

### MCP tool surface

- Read (ship first): `get_work_item` (type, parent, children `{id, type,
  state}`, reconcile), `query_work_items` (+ `type`, `parent`),
  `get_context(item, stage)` (stage projection + parent projection only),
  `get_derived_state`, `list_permitted_actions`.
- Enforcement: `claim_next(role)`, `submit(item, output)`,
  `raise_flag(item, category, text)` → flag id,
  `ask_decision(item, question, options)`, `check_file_scope(item, path)`.
- Human: `answer_decision(item, answer)`.
- No agent-visible status/owner/section/relation writes.
- Blank flag/decision text → `schema-invalid` before domain commands
  (F-27).

### Workflow definition source

- YAML adapter; `workflow.schema.json` (embedded) validates on load; path
  from `IOptionsMonitor<WorkflowOptions>`.
- Sample `samples/kanban.workflow.yaml`: story (vault pipeline states),
  task, finding, flag; pairs story→task, story→finding, task→finding,
  *→flag; story review `child-items`, task review `activity-records`;
  gates and advance as above (F-33 via gates); per-type `awaiting-human`
  park with a `human` `answer`; `reviewed`/`needs-revision` rules;
  per-stage schemas under `samples/schemas/`.
- Mermaid export: one state diagram per type + one type-hierarchy graph.
- Tracker-native definitions later; legal moves = tracker ∩ ours.

### Rejected alternatives

- Children embedded in the parent note: siblings share one token, so
  concurrent child claims collide (BA constraint).
- A `children` list on the parent: every child create writes the parent
  and collides with the parent's own agent. `parent` on the child +
  backlinks suffice.
- Parent-first multi-note writes: a failed child create leaves a committed
  parent pointing at nothing.
- Cascade on parent obsolete/cancel (F-33 b): gates express it.
- Vault-wide one-off migration (F-32 a): user chose per-item.
- LangGraph / Temporal / Elsa / Workflow Core / Stateless / Langflow: Rev 5
  reasons (second source of truth, code-configured, or not an enforcement
  host).
- Per-command provider port; separate decisions store; async `IGuard`:
  Rev 5 reasons.

### Open decisions

- None. Gates: F-9 (before T11), F-10 (before T14).

### Technical tests (key)

- Definition: every invariant above fails load, all reported at once;
  `"*"` expansion; another type's state → `undeclared-state`; flag type
  missing under one type → fails; `ChildItems` type not allowed → fails;
  advance trigger without a `rollup` transition → fails.
- Policy: gate `all-in`/`none-in`/`Min` with each offending child named;
  uncommitted children ignored by gates; advance fires only with ≥ 1 child
  and all in state; readiness per rule (parent state, ancestor dep, sibling
  dep at `satisfies-siblings`, unflagged terminal dep, foreign live lease);
  reconcile per violation code incl. chain break and cycle; derived rules
  over activities and children; applier: children create/update/reject,
  review outcome/finding mismatch, both feedback modes.
- Application: submit order = children, then item, then parent; item 412 →
  children uncommitted and listed; advance race (two sibling commits) →
  exactly one parent move; sibling claims concurrently both succeed;
  raise_flag writes only the flag note.
- Obsidian: create = POST temp → MOVE no-overwrite; 409 → temp DELETEd +
  `already-exists`; sweep deletes only expired temp notes; temp folder
  excluded from reads/queries; fitness: no `PUT` anywhere, POST/MOVE only
  in `CreateNoteAsync`, DELETE only on `TempFolder` paths; legacy parse per bullet shape, unparseable → blocking;
  migration fault injected at each step → re-read loses nothing, re-run
  completes; union read with `migration-incomplete`.
- Mcp: role → tools map from the sample; `answer_decision` hidden for
  agents; CLI verb exits 0/2 only.

### Parallelism

T2 → T3 → T4 → T5 (one Domain chain: each removes what the next rebuilds,
so every commit builds). T3 → T6. T8 reopen is independent.
{T5, T6} → T7. {T6, T8} → T9. T9 → T11 (F-9). {T9, T10, T11} → T16.
{T5, T7, T9} → T10. {T10, T11} → T12 ∥ T17. T10 → T13.
{T12, T13, T17} → T14 (F-10). {T12, T13, T16, T17} → T15.
Parallel groups: {T4, T6}, {T8, Domain chain}, {T12, T13, T16, T17}.

## Test Plan

### Rev 6 — qa redo

Test cases below are Rev 5 and trace to the embedded-task design. Redo
against Rev 6 Technical Direction:
- Still valid: TP-01–05 (T2; add new codes/VOs), TP-45–46 (T6), TP-60–67
  (T8; TP-60 changes: POST allowed only in create).
- Redo: TP-10–18 (T3), TP-20–28 (T4; TP-24, TP-28 obsolete), TP-30–44 (T5),
  TP-47 (T6), TP-50–56 (T7), TP-70–76 (T9), TP-80–88 (T10), TP-90–97
  (T11), TP-100–119 (split T12/T17), TP-120–127 (T13: item scope, no task
  arg), TP-140–148 (T15).
- New: T16 (migration), T17 (submit, rollups), T8 create, T9 legacy parse.
- Traceability: UC-12 changed; UC-15–22 new; AC groups Types and
  hierarchy, Rollups, Claiming (any type), Review feedback, Flags, Derived
  (children), Query by parent / parent sections.
- Checked boxes on T3/T4 cases no longer prove Rev 6 behavior.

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

Abbreviations: `D` = `src/AgentWorkflow.Domain`, `A` =
`src/AgentWorkflow.Application`, `I` = `src/AgentWorkflow.Infrastructure`,
`M` = `src/AgentWorkflow.Mcp`, `T` = `tests/AgentWorkflow.Tests`.
- `scope:` = each task's file-scope globs (expand abbreviations to
  repo-relative paths). Every task also includes `*.csproj` package edits
  for its own project.
- Rev 6 reopens: status `backlog (reopened Rev 6)`; the list is the whole
  rework, nothing else changes.

- **AGENTWF-US-001-T0**: Repo baseline. status: done. depends-on: []
- **AGENTWF-US-001-T1**: Scaffold (`.slnx`, 5 projects, references, test
  packages, layer fitness test, stdio host). status: done (cloud, DSL
  waived). depends-on: [[AGENTWF-US-001-T0]]
- **AGENTWF-US-001-T2**: Domain primitives. status: backlog (reopened Rev 6;
  f97d6e3 reviewed clean).
  - Add `ItemTypeName`, `OperationId`.
  - `ViolationCode` + `undeclared-type`, `illegal-child`,
    `hierarchy-cycle`, `rollup-blocked`, `unfired-rollup`,
    `uncommitted-child`, `legacy-format`, `legacy-unparseable`,
    `migration-incomplete`, `malformed-note`, `already-exists` (F-35).
  - Move `ReconcileReport` (D/Policy) and `ValueList<T>` (D/WorkItems) into
    Primitives; `FileScope`/`Outcome` reuse `ValueList` equality (F-27).
  - `Versioned<T>` + `StoreReport` (default empty).
  - T2 review notes: `Outcome.Combine` throws on a null element;
    `NonBlankString` ctor `private protected`; one shared `IsCustom`.
  - scope: `D/Primitives/**`, `D/Policy/ReconcileReport.cs`,
    `D/WorkItems/ValueList.cs`, `T/Domain/Primitives/**`.
  - depends-on: [[AGENTWF-US-001-T1]]
- **AGENTWF-US-001-T3**: `WorkItem` aggregate. status: backlog (reopened
  Rev 6; additive only, deletions are in T4).
  - `Type`, `Parent`, `Scope`, `Origin`; `WorkItem.Create` + `Created`
    change; `Release`, `Retitle`, `SetScope`; `TransitionRecord.Op`;
    `Activity.Findings` + `FindingRecord`; `SetRelations` rejects
    `parent`/`child`.
  - scope: `D/WorkItems/**`, `T/Domain/WorkItems/**`.
  - depends-on: [[AGENTWF-US-001-T2]]
- **AGENTWF-US-001-T4**: `WorkflowDefinition` as a type registry. status:
  backlog (reopened Rev 6; supersedes the F-29/F-30 reopen list).
  - `ItemTypeDefinition`, `StateDefinition` (+ `SatisfiesDependencies`,
    `SatisfiesSiblings`), `StageDefinition` (+ `ParentProjection`,
    `ParentStates`, `Review`), `ReviewSettings`, `FeedbackMode`,
    `OutputMap.Children`, `ChildRule`, `GateRule`, `AdvanceRule`,
    `Quantifier`, `DerivedStateRule` + `DerivedCondition`, `FlagType`,
    `FindingType`, `TypeOf`; invariants per Technical Direction; `ask`
    synthesized per type.
  - Delete the single-type and embedded-task model: `TaskStates`,
    `TaskSettings`, `WorkUnit`; `PipelineTask`, `Flag`, `TaskDependency`,
    `TaskId`, task/flag commands and changes, `TransitionRecord.Task`,
    `Activity.Task`.
  - Policy compile-only: route lookups through `TypeOf`; delete
    `TaskReadiness`, `AllTasksAtGuard`, task branches in `LeaseRules`,
    `Reconciliation`, `OutputApplier`, and their tests. No new policy
    behavior (T5).
  - scope: `D/Workflows/**`, `D/WorkItems/**`, `D/Policy/**`,
    `D/Primitives/TaskId.cs`, `T/Domain/**`.
  - depends-on: [[AGENTWF-US-001-T3]]
- **AGENTWF-US-001-T5**: Policy for typed items. status: backlog (reopened
  Rev 6; 5ccd8c0 review findings folded in).
  - `ItemContext`; `Evaluate` with gates (`rollup-blocked`);
    `EvaluateAdvance`; `Readiness`; `Reconcile` (new codes, chain
    continuity `records[i].From == records[i-1].To`, uncommitted child,
    persisted gate break, `unfired-rollup`); `Derive` with conditions;
    `OutputApplier` → `SubmitPlan` (children, review feedback modes);
    `OutputKeys` consts for every wire key; `ChildIds`.
  - scope: `D/Policy/**`, `T/Domain/Policy/**`.
  - depends-on: [[AGENTWF-US-001-T4]]
- **AGENTWF-US-001-T6**: Persistence ports. status: backlog (reopened Rev 6).
  - `IWriter.SaveAsync` `expected` nullable (create); `WorkItemFields.Type`,
    `.Parent`; `ChildOf`; `RelationTo(parent|child)` → `not-supported`.
  - scope: `D/Persistence/**`, `T/Domain/Persistence/**`.
  - depends-on: [[AGENTWF-US-001-T3]]
- **AGENTWF-US-001-T7**: Definition adapter. status: backlog (rescoped).
  - `I/Workflows/`: `YamlWorkflowDefinitionReader`, `workflow.schema.json`
    (typed model; scalar-or-list unions), `WorkflowOptions`,
    `OutputSchemaGuard`, `GuardResolver`, `MermaidExporter` (per type +
    hierarchy), `StateKind`/`Quantifier`/`FeedbackMode` parse (F-27).
  - Samples: `samples/kanban.workflow.yaml` (4 types, both feedback modes,
    gates incl. F-33, advance, `human` answer), `samples/schemas/*.json`.
  - scope: `I/Workflows/**`, `samples/*.yaml`, `samples/schemas/**`,
    `T/Infrastructure/Workflows/**`.
  - depends-on: [[AGENTWF-US-001-T5]], [[AGENTWF-US-001-T6]]
- **AGENTWF-US-001-T8**: Obsidian transport. status: backlog (reopened
  Rev 6; prior reopens reviewed clean incl. security).
  - `CreateNoteAsync(id, markdown)`: POST temp → MOVE no-overwrite; 409 →
    DELETE temp, `already-exists` (Technical Direction › Obsidian layout).
  - `TempNoteSweeper`; `ObsidianOptions` `TempFolder`, `TempNoteMaxAge`,
    `TempSweepInterval` + validation (not inside `NotesFolder`).
  - Fitness: `PUT` never; POST/MOVE only inside `CreateNoteAsync`; DELETE
    only on `TempFolder` paths.
  - scope: `I/Obsidian/Transport/**`, `T/Infrastructure/Obsidian/Transport/**`,
    `T/Architecture/StoreWriteFitnessTests.cs`.
  - depends-on: [[AGENTWF-US-001-T2]]
- **AGENTWF-US-001-T9**: Obsidian reader. status: backlog (rescoped).
  - `ObsidianWorkItemReader`, `WorkItemNoteMapper` (typed layout),
    `JsonLogicTranslator` (+ `type`, `parent`), capabilities; version GET
    before note GET; `SearchHit.Filename` re-validated (F-27); hits
    outside `NotesFolder` (incl. `TempFolder`) dropped.
  - Legacy read: `LegacyNoteParser`, `LegacyReadingOptions`
    (`TypeByIdPattern`, `TaskType`), embedded ∪ note children, query
    merge, store warnings.
  - scope: `I/Obsidian/Reading/**`, `I/Obsidian/Legacy/Parsing/**`,
    `T/Infrastructure/Obsidian/Reading/**`,
    `T/Infrastructure/Obsidian/Legacy/Parsing/**`.
  - depends-on: [[AGENTWF-US-001-T6]], [[AGENTWF-US-001-T8]]
- **AGENTWF-US-001-T10**: Read path end to end. No write tools. status:
  backlog (rescoped).
  - `A/`: `IActorContext`, `ItemContextLoader` (parent, ancestors ≤
    `MaxDepth`, children, deps; shared by T12, T13, T17), read use cases,
    role → tools map.
  - `M/`: `ActorContext`, read tools (type/parent/children, parent
    projection), ListTools/CallTool filters, `Outcome` → tool-result
    mapper, DI composition (`HttpClient.Timeout = InfiniteTimeSpan`, F-26).
  - scope: `A/*.cs`, `A/Reading/**`, `A/Context/**`, `M/*.cs`,
    `M/Tools/Reading/**`, `M/Composition/**`, `T/Application/Reading/**`,
    `T/Application/Context/**`, `T/Mcp/Reading/**`.
  - depends-on: [[AGENTWF-US-001-T5]], [[AGENTWF-US-001-T7]],
    [[AGENTWF-US-001-T9]]
- **AGENTWF-US-001-T11**: Obsidian writer. status: backlog (rescoped). Gate:
  F-9.
  - `ObsidianWorkItemWriter`: change → PATCH in the layout order; `Created`
    → render + `CreateNoteAsync`; token chaining or re-GET (F-9); legacy
    note → `rejected` (`legacy-format`) until decorated (T16).
  - scope: `I/Obsidian/Writing/**`, `T/Infrastructure/Obsidian/Writing/**`.
  - depends-on: [[AGENTWF-US-001-T9]]
- **AGENTWF-US-001-T12**: Enforcement: claim, flags, decisions. status:
  backlog (rescoped).
  - `ClaimNext` (any type, held renew, ordering, `no-ready-task`),
    `RaiseFlag` (flag child), `AskDecision`, `AnswerDecision`; tools.
  - scope: `A/Enforcement/Claiming/**`, `A/Enforcement/Flags/**`,
    `A/Enforcement/Decisions/**`, `M/Tools/Enforcement/Claiming/**`,
    `M/Tools/Enforcement/Flags/**`, `M/Tools/Enforcement/Decisions/**`,
    `T/Application/Enforcement/{Claiming,Flags,Decisions}/**`.
  - depends-on: [[AGENTWF-US-001-T10]], [[AGENTWF-US-001-T11]]
- **AGENTWF-US-001-T13**: File scope (item-level). status: backlog
  (rescoped).
  - `D/FileScope/`: `FileScopePolicy`, `IGlobMatcher`;
    `I/FileScope/GlobMatcher`; `A/FileScope/CheckFileScope`;
    `M/`: `check_file_scope(item, path)`, `hook pre-tool-use` verb,
    `HookOptions`. Hook tests as Rev 5 (symlinks, worktree `.git` file,
    new files, timeout, exit 0/2).
  - scope: `D/FileScope/**`, `I/FileScope/**`, `A/FileScope/**`,
    `M/Tools/FileScope/**`, `M/Cli/**`, `M/Program.cs`,
    `T/**/FileScope/**`, `T/Mcp/Cli/**`.
  - depends-on: [[AGENTWF-US-001-T10]]
- **AGENTWF-US-001-T14**: Client samples (`samples/claude-code/`): per-role
  `.mcp.json` (agent roles + `human`), vault Write/Edit deny, PreToolUse
  hook entry, README residual. Test parses the samples. Gate: F-10.
  status: backlog.
  - scope: `samples/claude-code/**`, `T/Samples/**`.
  - depends-on: [[AGENTWF-US-001-T12]], [[AGENTWF-US-001-T13]],
    [[AGENTWF-US-001-T17]]
- **AGENTWF-US-001-T15**: Integration tests (fake Obsidian handler).
  status: backlog (rescoped).
  - Rev 5 cases, plus: sibling claims concurrently both succeed; review
    creates N findings, one moves alone; last task done advances the
    story; item 412 after child creates → uncommitted children blocked;
    legacy read, write converts, fault at each migration step loses
    nothing and re-run completes.
  - scope: `T/Integration/**`.
  - depends-on: [[AGENTWF-US-001-T12]], [[AGENTWF-US-001-T13]],
    [[AGENTWF-US-001-T16]], [[AGENTWF-US-001-T17]]
- **AGENTWF-US-001-T16**: Legacy micro-migration (F-32). status: backlog.
  - `MigratingWorkItemWriter` (decorator) + `LegacyNoteConverter`: steps
    1–5 of Legacy format; idempotent; registered in the composition root.
  - scope: `I/Obsidian/Legacy/Migration/**`,
    `T/Infrastructure/Obsidian/Legacy/Migration/**`,
    `M/Composition/ObsidianMigration.cs`.
  - depends-on: [[AGENTWF-US-001-T9]], [[AGENTWF-US-001-T10]],
    [[AGENTWF-US-001-T11]]
- **AGENTWF-US-001-T17**: Enforcement: submit + rollups. status: backlog.
  - `Submit` (single and multi-note order, `IOperationIdSource`, review
    feedback modes, uncommitted-child result, lease release),
    `RollupAdvance` (post-commit re-read, fire, `unfired-rollup` on fail);
    `submit` tool.
  - scope: `A/Enforcement/Submitting/**`, `A/Enforcement/Rollups/**`,
    `M/Tools/Enforcement/Submitting/**`,
    `T/Application/Enforcement/{Submitting,Rollups}/**`.
  - depends-on: [[AGENTWF-US-001-T10]], [[AGENTWF-US-001-T11]]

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
  - Does frontmatter `replace` work with an object value (`lease`) and an
    object list (`activities`, `transitions`)?
  - Rev 6: the `tasks` list and `some`-over-tasks questions are moot
    (children are notes).
  - F-35: is MOVE's exists-check + rename atomic w.r.t. other API requests
    (two concurrent MOVEs to one destination → exactly one 409)? Does POST
    create a missing `TempFolder`? `Destination` path format; DELETE on a
    temp note. Non-atomic → re-plan create before T11.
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
  T11: coalesce `TaskUpserted` (moot, Rev 6).
  T12/Mcp: reject blank flag/decision text as values before domain
  commands (they throw). T9: re-validate `SearchHit.Filename` via id
  guard; JsonLogic translator owns injection safety. T7: `StateKind` has
  no parse factory. `ValueList<T>` equality duplicated 3× (FileScope,
  Outcome, ValueList) → move to Primitives. Rev 6 owners: T2 (ValueList),
  T7 (parse), T9 (SearchHit), Mcp blank text (T12/T17).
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
- **F-32** (resolved, business-analyst, scope-question): existing vault items
  (incl. this one) embed tasks and flags. User decision 2026-09-25: (b)
  read embedded entries as typed children; any write converts the touched
  item only (micro-migration: child notes created and verified first,
  parent rewritten last with token check, `type` as commit marker,
  idempotent re-run). Legacy notes lack `type`; the reader maps it by id
  pattern (else blocking). Technical Direction › Legacy format; T9, T16.
- **F-33** (resolved, business-analyst, scope-question): parent to
  obsolete/cancelled with open children is blocked by definition gate
  rules; no cascade. User decision 2026-09-25. Sample gates in T7.
- **F-34** (resolved, architect, scope-question): Claiming AC requires "every
  `depends-on` item … dependency-satisfying" and "every sibling dependency
  … sibling-satisfying". For a sibling dep (sample: task in-review) both
  can't hold. Planned reading: sibling deps use `satisfies-siblings` only;
  the general rule covers non-sibling deps. BA to confirm or reword.
  Resolved: user decision 2026-09-26 — sibling deps satisfied by the type's
  `satisfies-siblings` states, others by `satisfies-dependencies`; both per
  type. BA rewording the AC. Technical Direction already matches.
- **F-35** (resolved, architect, design-gap): child notes need creation; the
  plugin appears to create only via `PUT` (forbidden) or `POST` (append,
  creates if missing; no conditional create known; medium confidence). Proposed: allow `POST /vault/<id>.md`
  only inside `CreateNoteAsync`, as GET-404 → POST → verify-read; a
  collision is `precondition-failed` + `malformed-note`. Needs user
  approval (exception to the PATCH-only write rule) and live-plugin check
  of POST semantics. Gate before T8 reopen.
  Resolved: user decision 2026-09-26 — POST to a unique temp note, MOVE
  without overwrite (409 → DELETE temp, `already-exists`); per plugin
  openapi. MOVE atomicity added to the F-9 gate. T2, T8, T9, T16 updated.
- **F-36** (open, qa, goal-deviation): sample finding rules reinterpret
  "non-terminal finding" (AC Rollups 2, Derived state 1) as state `open`
  (+ `fixed` in the gate). A `fixed` finding reads neither `reviewed` nor
  `needs-revision` per AC; a finding parked in its type's park (it has
  stages, so it has one) passes `none-in: [open, fixed]`, so the story can
  reach `done`. Finding and flag types are `...` in Technical Direction:
  states, terminal set, stages/roles undeclared, so AC Rollups 2, Review
  feedback 4, Flags 3, Structure 4 aren't traceable. Blocks test-planned.
- **F-37** (open, qa, design-gap): F-33 sample gate `child: [task,
  finding]` with one mixed state list (`done` … `verified`, `wont-fix`)
  vs load invariant "states declared in the right type" (another type's
  state → `undeclared-state`). Per-child-type semantics undefined: split
  per type or define union rule. Blocks test-planned.
- **F-38** (open, qa, design-gap): legacy embedded children share the
  parent token. Two concurrent claims on siblings of one legacy parent:
  first micro-migrates, second fails step 1 (`precondition-failed`) —
  contra AC Types and hierarchy 6 ("both succeed"). Needs a legacy
  carve-out or accepted residual. Non-blocking.
- **F-39** (resolved, qa, scope-question): AC Persistence 1 says every
  Obsidian write is a `PATCH`; F-35 (user-approved) adds POST temp +
  MOVE + DELETE temp for create. AC wording stale; reword. Non-blocking.
  Resolved: business-analyst split P1 into P1-P4 (edit = token-checked
  partial update; create-if-absent → `already-exists`; delete temp only;
  Obsidian verb fitness). Traceability row P1 → P1-P4 is qa's.
