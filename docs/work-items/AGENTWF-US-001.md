---
id: AGENTWF-US-001
title: Build C# stdio MCP workflow-enforcement server over normalized work-item stores
status: architected
owner: ""
blocked: "no"
tags:
  - work-item
repo: AgentWorkflow
supersedes: "[[WI-075]]"
---

# AGENTWF-US-001 - Build C# stdio MCP workflow-enforcement server over normalized work-item stores

Rev 5 (2026-09-25): architect pass (F-7), updated for F-11, F-12 and
F-14.

## Description

- Pipeline agents mutate vault notes directly (PowerShell scripts + Obsidian
  REST). Whole-file `PUT` ignores `If-Match` and hand-rebuilds frontmatter,
  which is the root cause of the data-loss bugs (WI-035, WI-050 F-2,
  WI-054-class). Agents also misuse `status: reviewed` because status and
  review outcome aren't structurally separate.
- Workflow rules live in prompts. Agents drift from them, and every stage
  reads the whole note (WI-079 ≈ 45 KB ≈ 11k tokens per read).
- Build: a stateless C# stdio MCP server that acts as policy enforcement point
  and anti-corruption layer:
  - The workflow is a configured state machine. The server enforces it:
    legal transitions, role gating, guards, schema-checked stage output.
  - Humans answer parked decisions through the same server, so resume is
    a checked transition, not a hand edit.
  - Hooks extend enforcement to non-MCP actions: file edits are checked
    against the claimed task's declared file scope.
  - Each stage gets only the context slice it needs.
  - Normalized read/write ports over work-item stores (Obsidian first;
    GitHub/Linear/Jira later).
  - No workflow state is held in AgentWorkflow. The work-item store is the
    only source of truth.
- Not in scope: orchestration/dispatch (which agent runs next, retries,
  wake-ups), hosting agents, LLM middleware, being a tracker.

## Use Cases

- As a pipeline agent, I want to query work items by status/owner/tags/
  relations/sections through one abstraction, so that query logic doesn't
  change when the backend changes.
- As a pipeline agent, I want to claim the next item for my role, so that I
  only ever see items in my role's entry state.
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
- As a task-level agent (e.g. dev), I want to claim exactly one ready task
  at a time, so that I never start work whose dependencies aren't met or
  that another agent holds.
- As a human, I want to answer a parked item's pending decision with
  `answer_decision`, so that the item resumes where it stopped.
- As the maintainer, I want an agent's file edits checked against its
  claimed task's declared file scope, so that agents can't change files
  outside the task they own.

## Acceptance Criteria

Query / read
- Given a query predicate over status/owner/tags/relations/sections, when a
  field is outside the adapter's declared capabilities, then the result is
  an explicit `NotSupported(field)`, never a silently empty or partial
  result.
- Given `get_context(item, stage)`, when called, then it returns only the
  sections the stage's projection declares, not the whole note.
- Given an untyped prose mention of a work-item id, when parsed, then it
  becomes a `references` relation.
- Given a typed relation written to an Obsidian item, when read back, then
  it round-trips to the same canonical kind and is stored as a frontmatter
  wikilink.

Enforcement
- Given a role and a workflow definition, when `claim_next(role)` is called,
  then it returns only items in that role's entry state with no live lease,
  and atomically (token-checked) sets owner + lease expiry.
- Given `submit(item, output)`, when the output fails the stage schema or
  any guard (DoR, DoD, lease, role), then it is rejected with every failing
  reason, and nothing is written.
- Given a valid `submit`, when accepted, then the item moves to the single
  legal next state and a transition record `{from, to, role, at}` is
  written in the same token-checked write.
- Given a role session, when tools are listed, then only tools legal for
  that role are exposed.
- Given `raise_flag` or `ask_decision`, when called in any stage, then it is
  always permitted. `ask_decision` parks the item as `awaiting-human` and
  appends to the decisions queue.
- Given an item whose persisted state couldn't have been reached by a legal
  transition (e.g. a human edit), when read, then it is returned with a
  reconcile flag, not trusted silently.
- Given a status value not declared in the workflow definition (e.g.
  `reviewed`), when written, then it is rejected by definition lookup, not
  by a string check in the tool layer.

Task claiming (stages whose unit of work is a task)
- A task is ready when: it is `backlog` with no live lease held by another
  actor; its item is in the role's entry state; every item-level
  `depends-on` item is `done`; every same-item task dependency is
  `in-review` or later; every cross-item task dependency is `done`.
- Given an agent with no live task claim, when it claims, then it is
  assigned exactly one ready task (lowest item `priority` first, then task
  order), with owner + lease expiry set in one token-checked write.
- Given a successful claim, then the result carries item id, task id, the
  task's declared file scope, and lease expiry.
- Given an agent already holding a live task claim, when it claims again,
  then it gets that same task back and no second task is assigned.
- Given two agents claiming concurrently, then at most one is assigned a
  given task; the loser's write fails on the token and it is not assigned
  that task.
- Given a task leased by another actor whose lease has expired, then it is
  ready (stealable); given the agent's own expired lease, then it still
  holds the task until another actor steals it.
- Given no ready task, when claiming, then the result is `no-ready-task`
  listing each blocked candidate with its unmet reason (dep id + status,
  or lease holder), and nothing is written.
- Given an agent's accepted task submission, then its task claim is
  released in the same write.
- The task an agent holds a live claim on is the "claimed task" for file
  scope checks.

Decisions
- Given an item in `awaiting-human` with a pending decision, when a human
  calls `answer_decision(item, answer)`, then the answer, answerer, and time
  are written onto the item's decision entry, and the item returns to the
  state it was in before `ask_decision`, with a transition record, in one
  token-checked write.
- Given an agent role session, when tools are listed, then
  `answer_decision` is absent; when it is called anyway, then it is
  rejected as `role-denied` and nothing is written.
- Given an item not in `awaiting-human`, when `answer_decision` is called,
  then it is rejected and nothing is written.

File scope
- Given a claimed task, its declared file scope is a list of glob patterns
  relative to the repo root.
- Given a PreToolUse hook on a file-editing tool, when it calls
  `check_file_scope(item, task, path)` with a path matching the task's
  scope, then the edit is allowed.
- Given a path outside the task's scope, when checked, then the edit is
  blocked with a reason naming the path and the declared scope.
- Given a path that normalizes outside the repo root (e.g. `..`, absolute
  path elsewhere), when checked, then it is blocked, never matched against
  globs un-normalized.
- Given a task (or item) with no declared file scope, or no claimed task,
  when checked, then the edit is blocked with reason `no-file-scope`
  (fail closed).
- Given the server is unreachable or errors, when the hook runs, then the
  edit is blocked (fail closed).

Derived state
- Given status `in-review` and an activity `{review-pass, clean}`, then
  derived `reviewed` is true. Given an unresolved `{review-pass, findings}`,
  then derived `needs-revision` is true. Neither is persisted or settable.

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
- `WorkItem`: id, title, state, lease, tags, relations, tasks, flags,
  sections, activities, transitions, decisions. Commands record
  `PendingChanges` (see Writes).
- `WorkflowDefinition` (read-only): states (flagged terminal / park),
  stages, transitions, derived-state rules. `Create(...)` checks invariants
  and returns `Outcome<WorkflowDefinition>`.
- `TransitionRecord {from, to, role, actor, at}` lives on the item. Split it
  out only if the dashboard needs cross-item history the store can't query.

`WorkflowDefinition` parts
- `StageDefinition`: state, role, `unit` (`item` | `task`), lease
  duration, projection (`SectionName[]`), output `SchemaRef?`,
  output-field → section mapping. Task stages add: task entry status (dev:
  `backlog`), task submit target (dev: `in-review`), same-item dependency
  threshold (dev: `in-review`).
- `TaskStates`: ordered list (sample: `backlog`, `in-review`, `done`).
  "In-review or later" means by position in this list. Task in-progress is
  derived (entry status + live lease), not stored.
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

Value objects: `WorkItemId`, `TaskId`, `WorkflowId`, `StateName`,
`RoleName`, `ActorId`, `SectionName`, `FileScope` (repo-relative globs), `TriggerName`, `ActivityKind`,
`ActivityOutcome`, `RelationKind`, `ConcurrencyToken`, `Lease(owner,
expires)`, `Versioned<T>`.
- `StateName` values come from the definition, never a fixed set.
- `ActivityKind`/`ActivityOutcome`/`RelationKind`/`ViolationCode`:
  well-known statics + `Custom`.

Entities: `Activity` (append-only; `Resolve` is the only mutation),
`Relation`, `Flag`, `PipelineTask` (id, title, status, `Lease?`,
`FileScope`, depends-on: task/item ids),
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
  `path-outside-root`, `no-ready-task`, `dependency-unmet`.
- Exceptions only for faults (I/O, 5xx, bugs). Mcp maps both to tool errors
  in one place.

`WorkflowPolicy` (pure domain service)
- `PermittedTriggers(def, item, actor, now)`: feeds `list_permitted_actions`.
- `Evaluate(def, item, actor, trigger, output, now) →
  Outcome<TransitionDefinition>`: role, lease, `when`, then every guard.
  Accumulates all violations; no short-circuit.
- `Reconcile(def, item) → Violation[]`: undeclared state; last transition
  `to` ≠ state (torn write or human edit); illegal `from → to` in history.
  Returned as a read-time annotation, never persisted by a read.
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
- Item stage: sets the item `Lease(actor, now + leaseDuration)`; no state
  change.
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
     are `done`; same-item task deps are at or past the threshold;
     cross-item task deps are `done`. The use case pre-fetches dependency
     items (the policy stays sync).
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
  the task to the submit target and clears its lease in the same save. When
  every task has reached that target, the same save also fires the item
  transition with trigger `tasks-complete` (guard `all-tasks-at`). Item
  stages are unchanged.

Decisions and flags
- `ask_decision` fires trigger `ask`: appends a `Decision` and moves to the
  park state (`awaiting-human`) in one save.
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
  relative to `git rev-parse --show-toplevel` of its cwd, so worktrees work.
- Entry points: MCP tool `check_file_scope(item, task, path)`, and CLI verb
  `check-file-scope --actor <id> --path <p>` for hooks, which resolves the
  claimed task (live task lease owner) itself. Exit 0 allow,
  exit 2 block with the reason on stderr.
- Fail closed in the hook: non-zero exit, timeout or missing binary →
  block (T14 sample).
- How a task becomes assigned is not specified: F-14.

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
- `tasks: [{id, title, status, lease, scope, depends-on}]` in frontmatter,
  so readiness and held claims are JsonLogic-queryable, and a claim
  replaces one field. Task prose stays in the body `## Tasks`, keyed by id.
- Body: sections by heading. `## Flags` keeps the existing bullet format.
- `references` relations are derived on read from prose id mentions and
  never persisted.

### Obsidian adapter

- Token: `GET /vault/{path}` with `Accept:
  application/vnd.olrapi.document-map+json` → `version`.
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
4. Hooks cover non-MCP actions: a PreToolUse hook on edit tools calls the
   `check-file-scope` CLI verb, fail closed.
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
  obsolete/cancelled terminal; `awaiting-human` park with a `human`-only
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
  releases the lease; the last task fires `tasks-complete`.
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

## Tasks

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
  `Violation`, `ViolationCode`. status: backlog.
  scope: `D/Primitives/**`, `T/Domain/Primitives/**`.
  depends-on: [[AGENTWF-US-001-T1]]
- **AGENTWF-US-001-T3**: `WorkItem` aggregate. `D/WorkItems/`: `WorkItem`,
  `Activity`, `Relation`, `Flag`, `PipelineTask` (status, `Lease`,
  `FileScope`, deps),
  `TransitionRecord`, `Decision`, `WorkItemChange` + subtypes.
  - Commands: `Claim`, `ClaimTask`, `ReleaseTask`, `ApplyTaskTransition`,
    `ApplyTransition`, `AppendActivity`,
    `ResolveActivity`, `RaiseFlag`, `AskDecision`, `AnswerDecision`,
    `ReplaceSection`, `SetRelations`, `UpsertTask`. Each records changes.
  - status: backlog. scope: `D/WorkItems/**`, `T/Domain/WorkItems/**`.
  - depends-on: [[AGENTWF-US-001-T2]]
- **AGENTWF-US-001-T4**: `WorkflowDefinition` aggregate. `D/Workflows/`:
  `WorkflowDefinition`, `StateDefinition`, `StageDefinition` (+
  `WorkUnit`, task settings), `TaskStates`,
  `TransitionDefinition`, `TransitionTarget`, `GuardRef`, `SchemaRef`,
  `DerivedStateRule`. `Create` checks invariants, including the park
  ask/answer rules. status: backlog.
  scope: `D/Workflows/**`, `T/Domain/Workflows/**`.
  depends-on: [[AGENTWF-US-001-T2]]
- **AGENTWF-US-001-T5**: Policy + guards. `D/Policy/`: `WorkflowPolicy`
  (`PermittedTriggers`, `Evaluate` incl. `ReturnToOrigin`, `Reconcile`,
  `Derive`), `TaskReadiness`, `AllTasksAtGuard`, `IGuard`, `GuardContext`, `StageOutput`, `IGuardResolver`,
  `SectionsPresentGuard`, `FieldsPresentGuard`. status: backlog.
  scope: `D/Policy/**`, `T/Domain/Policy/**`.
  depends-on: [[AGENTWF-US-001-T3]], [[AGENTWF-US-001-T4]]
- **AGENTWF-US-001-T6**: Persistence ports. `D/Persistence/`: `IReader`,
  `IWriter`, `IWorkItemReader`, `ISpecification<T>` + node types +
  `IsSatisfiedBy`, `ProviderCapabilities`. status: backlog.
  scope: `D/Persistence/**`, `T/Domain/Persistence/**`.
  depends-on: [[AGENTWF-US-001-T3]]
- **AGENTWF-US-001-T7**: Definition adapter. `I/Workflows/`:
  `YamlWorkflowDefinitionReader`, `workflow.schema.json`, `WorkflowOptions`,
  `OutputSchemaGuard`, `GuardResolver`, `MermaidExporter`. Samples:
  `samples/kanban.workflow.yaml` (incl. the `human` answer transition),
  `samples/schemas/*.json`. status: backlog.
  scope: `I/Workflows/**`, `samples/*.yaml`, `samples/schemas/**`,
  `T/Infrastructure/Workflows/**`.
  depends-on: [[AGENTWF-US-001-T5]], [[AGENTWF-US-001-T6]]
- **AGENTWF-US-001-T8**: Obsidian transport. `I/Obsidian/`: `ObsidianClient`
  (document-map GET, search POST, PATCH), `ObsidianOptions`,
  `PatchInstruction`. 412 → `precondition-failed`. Fitness test: no
  `PUT /vault/` in `I/`. status: backlog.
  scope: `I/Obsidian/Transport/**`, `T/Infrastructure/Obsidian/Transport/**`,
  `T/Architecture/**`.
  depends-on: [[AGENTWF-US-001-T2]]
- **AGENTWF-US-001-T9**: Obsidian reader. `I/Obsidian/`:
  `ObsidianWorkItemReader`, `WorkItemNoteMapper` (layout above: prose →
  `references`, frontmatter `tasks`), `JsonLogicTranslator`,
  capabilities. status: backlog.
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
  - `A/Enforcement/`: `ClaimNext` (item + task modes), `Submit` (+ task
    submit, `tasks-complete`), `RaiseFlag`, `AskDecision`,
    `AnswerDecision` use cases (inject `TimeProvider`).
  - `M/Tools/Enforcement/`: the matching tools.
  - scope: `A/Enforcement/**`, `M/Tools/Enforcement/**`,
    `T/Application/Enforcement/**`.
  - depends-on: [[AGENTWF-US-001-T10]], [[AGENTWF-US-001-T11]]
- **AGENTWF-US-001-T13**: File scope. status: backlog.
  - `D/FileScope/`: `FileScopePolicy`, `IGlobMatcher`.
  - `I/FileScope/GlobMatcher` (FileSystemGlobbing).
  - `A/FileScope/CheckFileScope`.
  - `M/`: `check_file_scope` tool + `check-file-scope` CLI verb (exit 0/2).
  - scope: `D/FileScope/**`, `I/FileScope/**`, `A/FileScope/**`,
    `M/Tools/FileScope/**`, `M/Cli/**`, `M/Program.cs`,
    `T/**/FileScope/**`.
  - depends-on: [[AGENTWF-US-001-T10]]
- **AGENTWF-US-001-T14**: Client samples under `samples/claude-code/`:
  per-role `.mcp.json` entries (agent roles + `human`), vault Write/Edit
  deny, fail-closed PreToolUse file-scope hook. Gate: F-10 verified.
  status: backlog. scope: `samples/claude-code/**`.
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
