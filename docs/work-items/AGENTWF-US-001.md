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

Revision 2 (2026-09-25). Merges the post-architect design chat
(`docs/research/Plan conversation.md`) into rev 1. Rev 1's provider-CRUD
design is kept where the chat did not change it. Changes are listed under
Revision delta. F-7 asks the architect to confirm.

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
- As the ArchitectureDSL maintainer, I want every deviation from the DSL
  recorded as a flag (local builds only; see F-3), so that the DSL gap list
  is grounded in a real app.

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

## Technical Direction

### Stack

- `net10.0`, `TreatWarningsAsErrors`, shared props in `Directory.Build.props`.
- `AgentWorkflow.slnx`.
- Mcp host generated by `dotnet new mcpserver -t local` (stdio,
  `ModelContextProtocol`).
- Tests use xUnit v3 (`dotnet new xunit3`, Microsoft.Testing.Platform
  runner), Shouldly, NSubstitute and AutoFixture (+ `AutoFixture.Xunit3`).
- `AutoFixture.AutoNSubstitute` is not used: 4.18.1 caps NSubstitute < 6
  (NU1608). Revisit when it ships NSubstitute 6 support.
- `global.json`: SDK `10.0.100` with `rollForward: latestFeature`, so local
  10.0.3xx and cloud apt 10.0.1xx both resolve. Rev 1's exact 10.0.301 pin
  broke the cloud build.
- Mcp is self-contained on publish only (`PublishSelfContained`). Tests
  reference it, and NETSDK1151 forbids referencing a self-contained exe.
- Aspire: not used yet. Stdio servers are spawned by the MCP client, which
  owns stdin/stdout, so an AppHost can't launch them usefully. It becomes
  applicable with HTTP transport or a second service (dashboard, decisions
  UI, orchestrator). See Open decisions.

### Domain model

Aggregates
- `WorkItem` (was `PipelineWorkItem`; see F-8): id, title, state, owner,
  lease, tags, relations, tasks, flags, sections, activities, transitions.
- `WorkflowDefinition`: states; transitions `{from, to, trigger, roles,
  guards}`; per-role entry state; per-stage context projection (section
  list) and output schema ref; terminal states. Read-only.
- `TransitionRecord` lives on the item, not as a separate aggregate. Split
  it out only if the dashboard needs cross-item history the store can't
  query.

Value objects: `WorkItemId`, `TaskId`, `WorkflowId`, `StateName`,
`RoleName`, `SectionName`, `ActivityKind`, `ActivityOutcome`,
`RelationKind`, `ConcurrencyToken`, `Lease` (owner + expiry).
- `StateName` replaces rev 1's fixed `WorkflowStatus` enum-like set. Legal
  states come from the definition (configuration over hardcoding).
- `ActivityKind`/`ActivityOutcome`/`RelationKind` stay well-known statics +
  `Custom`.

Entities: `Activity` (append-only; only `resolved` is mutable, via an
explicit command), `Relation`, `Flag`, `PipelineTask`.

Derived (computed, no setter, never serialized): `Reviewed`,
`NeedsRevision`.

Domain service `WorkflowPolicy` (pure, hand-written, ~150 lines):
- `PermittedTriggers(definition, item, actor)`: drives the per-role tool list.
- `Evaluate(definition, item, actor, trigger, output)`: returns the legal
  target or all failing reasons.
- `IsReachable(definition, item)`: reconcile check.

### Ports (Domain)

Generic pair, one per aggregate, narrowed where needed:

```csharp
public interface IReader<TId, TAggregate>
{
    Task<Versioned<TAggregate>?> GetAsync(TId id, CancellationToken ct);
    IAsyncEnumerable<Versioned<TAggregate>> QueryAsync(ISpecification<TAggregate> spec, CancellationToken ct);
    ProviderCapabilities Capabilities { get; }
}

public interface IWriter<TId, TAggregate>
{
    Task<WriteResult> SaveAsync(TAggregate aggregate, ConcurrencyToken expected, CancellationToken ct);
}

public sealed record Versioned<T>(T Value, ConcurrencyToken Token);
```

- `IWorkItemReader : IReader<WorkItemId, WorkItem>` adds `GetSectionsAsync`
  for projections.
- `IReader<WorkflowId, WorkflowDefinition>` has no writer (YAGNI).
- `WriteResult`: `Saved(newToken)` | `PreconditionFailed` |
  `Rejected(reason)` (e.g. tracker refused).
- `ISpecification<T>` is the rev 1 predicate tree (And/Or/Not/FieldEquals/
  FieldIn/TagContains/RelationTo/SectionMatches).
- `IActorContext`: role + identity for the session (from `--role`).
- `IGuard`: composable, configured per transition. Pure guards (lease,
  section present, role) live in Domain. The schema guard (JSON Schema lib)
  implements it in Infrastructure.
- `IContextProjection`: stage → sections. Default implementation is driven
  by the definition.
- `IDecisionQueue`: append a decision `{item, question, options}`.

No-clobber with a whole-aggregate `SaveAsync` (replaces rev 1's
one-method-per-command port):
- The aggregate records typed pending changes (status set, section replaced,
  activity appended, relation list replaced, ...).
- The adapter maps each change to a targeted PATCH and never serializes the
  whole note.
- The absence of a raw write path is still the design.
- Multi-change atomicity is unverified. See F-9.

### Enforcement layers

The MCP server can't force a client to use it. Enforcement holds only with
all of these:

1. Remove other write paths. Pipeline agents get no obsidian MCP and a
   Write/Edit deny on the vault path. This lives in the pipeline's Claude
   Code config; this repo ships a sample.
2. Every mutation passes `WorkflowPolicy` (transition + role + guards +
   schema). Rejections carry reasons so agents can self-correct.
3. Per-role tool lists: one server entry per role (`--role dev`). The list
   is filtered by `PermittedTriggers`. Per-subagent MCP scoping in Claude
   Code is unverified (F-10).
4. Hooks cover non-MCP actions. A PreToolUse hook calls
   `check_file_scope(item, path)` (MCP tool or CLI verb) and blocks edits
   outside the claimed task's declared scope.
5. Reconcile on read: an unreachable state is flagged, not trusted.

`submit` flow:
`actor → reader(item+token) → definition → WorkflowPolicy → writer(state +
transition record, token) → decision queue / events`.

### MCP tool surface

- Read (ship first): `get_work_item`, `query_work_items`,
  `get_context(item, stage)`, `get_derived_state`, `list_permitted_actions`.
- Enforcement: `claim_next(role)`, `submit(item, output)`,
  `raise_flag(item, category, text)`, `ask_decision(item, question, options)`,
  `check_file_scope`.
- Rev 1's SetStatus/AssignOwner/SetSection/AddFlag/UpsertTask/
  AppendActivity/SetRelations become Application commands behind the
  enforcement tools. They are not agent-visible tools; raw status writes
  are what this item removes.
- `ask_decision` is queue-based (async; the human may be elsewhere). MCP
  elicitation (Claude Code ≥ v2.1.76) is an optional fast path when a human
  is attached.

### Workflow definition source

- YAML file adapter + JSON Schema validation on load. Ships a sample kanban
  mirroring the vault pipeline (backlog → defined → architected →
  test-planned → in-progress → in-review → done; obsolete/cancelled
  terminal).
- Mermaid export (~20 lines) for docs/dashboard.
- Tracker-native definitions (Jira, GitHub Projects, Linear) come later.
  Legal moves = the tracker's rules ∩ ours; AgentWorkflow is never looser.

### Obsidian adapter (unchanged from rev 1)

- Token: `GET /vault/{path}` with `Accept:
  application/vnd.olrapi.document-map+json` → `version`.
- Writes: `PATCH /vault/{path}` with a JSON instruction + `ifMatch`; 412 →
  `PreconditionFailed`. `PUT /vault/` is forbidden (fitness test).
- Query: `POST /search/` JsonLogic. Supported: FieldEquals, FieldIn,
  TagContains, And/Or/Not, SectionMatches (regexp), single-hop RelationTo.
  Unsupported → `NotSupported`: multi-hop traversal, cross-item aggregation.
- Relations: per-kind frontmatter lists of `"[[id]]"`.
- `IOptionsMonitor<ObsidianOptions>`, never `IConfiguration`.

### Verified constraints (Obsidian plugin, from WI-075 pass)

- `PATCH` JSON instruction + `ifMatch`; stale → 412, file untouched.
- `version` comes from the document-map accept header.
- `Markdown-Patch-Version` defaults to 2; never send 1.
- Frontmatter has no remove-item: read, filter, `replace` the whole field.
- A JSON body against a heading target → 400 InvalidPatchInstruction.

### Rejected alternatives

- LangGraph / Temporal as the state engine: the definition would live in a
  second source of truth (checkpoint store/history), and the engine is the
  smallest part. Temporal fits later as an orchestrator that calls these
  tools.
- Stateless library: configured in code; Domain can't reference it; ~150
  lines by hand is cheaper. Revisit only for hierarchical states.
- Elsa / Workflow Core: too heavy; second source of truth.
- Langflow: one more MCP client, not a host for enforcement.
- One method per command on the provider port (rev 1): replaced by the
  generic `IWriter` + change-set → PATCH (DRY across aggregates). F-9 covers
  the risk.

### Open decisions

- Activity log + transition records persistence. Recommendation:
  frontmatter lists, because derived states must be JsonLogic-queryable.
  The cost is read bloat. Confirm before T10.
- Aspire: add an AppHost when a second service lands, or switch Mcp to HTTP
  transport now to get the dashboard/OTel. Recommendation: stay stdio and
  add Aspire with the first non-stdio service.
- Flags as their own item type (`FLAG-NNN`, `parent` link): deferred until
  `Flag` is modeled (T3). Pipeline-wide doc changes happen outside this
  repo.

### Parallelism

T0 → T1 → T2 → {T3, T4, T5} → T6 (T4, T5) → T7 (T5) → T8 (T3, T5, T7) →
T9 (T6, T8) → T10 (T8) → T11 (T9, T10) → {T12, T13}.

## Tasks

- **AGENTWF-US-001-T0** — Repo baseline: `global.json`,
  `Directory.Build.props`, `.gitignore`, `CLAUDE.md` layering rules. status:
  in-progress (props/global.json/gitignore done in cloud; layering rules in
  CLAUDE.md pending). depends-on: []
- **AGENTWF-US-001-T1** — Scaffold: `.slnx`, 5 projects via `dotnet new`
  (classlib ×3, mcpserver, xunit3), references, test packages, layer
  fitness test, stdio host starts. status: done (cloud, DSL waived).
  depends-on: [T0]
- **AGENTWF-US-001-T2** — Value objects: WorkItemId, TaskId, WorkflowId,
  StateName, RoleName, SectionName, ActivityKind, ActivityOutcome,
  RelationKind, ConcurrencyToken, Lease, Versioned<T>. depends-on: [T1]
- **AGENTWF-US-001-T3** — `WorkItem` aggregate: entities, pending-change
  recording, derived Reviewed/NeedsRevision, transition records, lease.
  Tests assert derived states are not settable or serialized.
  depends-on: [T2]
- **AGENTWF-US-001-T4** — `WorkflowDefinition` aggregate + `WorkflowPolicy`
  + `IGuard` + pure guards (lease, role, section-present). depends-on: [T2]
- **AGENTWF-US-001-T5** — Ports: `IReader`/`IWriter`/`ISpecification`
  predicate tree/`ProviderCapabilities`/`WriteResult`/`IActorContext`/
  `IContextProjection`/`IDecisionQueue`. depends-on: [T2]
- **AGENTWF-US-001-T6** — YAML definition adapter + JSON Schema + schema
  guard + sample kanban + Mermaid export. depends-on: [T4, T5]
- **AGENTWF-US-001-T7** — Obsidian transport: typed client (document-map
  GET, search POST, PATCH), token, 412 → PreconditionFailed,
  `ObsidianOptions`. depends-on: [T5]
- **AGENTWF-US-001-T8** — Obsidian reader: Get/Query/GetSections, JsonLogic
  translation, capabilities, relation read, reconcile-on-read hook.
  depends-on: [T3, T5, T7]
- **AGENTWF-US-001-T9** — Application read use cases + read MCP tools
  (get_work_item, query_work_items, get_context, get_derived_state,
  list_permitted_actions) + per-role tool filtering. No write tools yet.
  depends-on: [T6, T8]
- **AGENTWF-US-001-T10** — Obsidian writer: change-set → PATCH, relation
  write, token chaining (F-9). depends-on: [T8]
- **AGENTWF-US-001-T11** — Enforcement use cases + tools: claim_next,
  submit, raise_flag, ask_decision (decision queue adapter),
  check_file_scope. depends-on: [T9, T10]
- **AGENTWF-US-001-T12** — Client integration samples: per-role `.mcp.json`
  entries, vault Write/Edit deny settings, PreToolUse file-scope hook.
  depends-on: [T11]
- **AGENTWF-US-001-T13** — Fitness + integration: no `PUT /vault/`, stale
  token neither writes nor corrupts, illegal transition rejected end-to-end.
  (Layer test already exists from T1.) depends-on: [T11]

## Revision delta (rev 1 → rev 2)

- Scope: provider CRUD → workflow enforcement + normalization.
- `IWorkItemProvider` (bespoke methods) → generic `IReader`/`IWriter` per
  aggregate.
- New aggregate `WorkflowDefinition`, domain service `WorkflowPolicy`,
  config-driven states (`StateName`) instead of the fixed `WorkflowStatus`
  set.
- New tools: claim_next, get_context, submit, raise_flag, ask_decision,
  check_file_scope, list_permitted_actions. Rev 1 write tools become
  internal commands.
- New: leases, transition records, reconcile-on-read, enforcement layers,
  decisions queue.
- Tooling: `.slnx`, mcpserver template, xUnit v3 + Shouldly + NSubstitute +
  AutoFixture; SDK roll-forward.
- Tasks renumbered T0–T13.

## Flags

- **F-1** (resolved, business-analyst, design-gap): canonical-relation
  round-trip is unverified against a second backend. The tradeoff is
  accepted; the first non-Obsidian adapter is a design revisit.
- **F-2** (resolved, business-analyst, design-gap): capability overstatement
  risk. The supported JsonLogic predicates are enumerated; multi-hop and
  aggregation are unsupported.
- **F-3** (open, user, undocumented-pattern): the ArchitectureDSL-first
  rule applies to local builds. It is waived for cloud sessions (user
  decision 2026-09-25): no adl CLI there. Cloud-built structure (T1) has no
  per-element DSL flags; re-run DSL locally if wanted.
- **F-5** (resolved, dev, build-failure): local T0 ADL scaffold succeeded;
  versionless `PackageReference` gap logged upstream. The local scaffold
  was never pushed; T1 was regenerated in cloud via `dotnet new`.
- **F-6** (open, business-analyst, design-gap): external design drafts in
  another repo are not yet reconciled. Out of reach for cloud sessions.
- **F-7** (open, user, design-gap): rev 2 Technical Direction comes from a
  design chat, not an architect pass. The architect should confirm or amend,
  especially the generic `IWriter` + change-set replacing rev 1's
  per-command port.
- **F-8** (open, dev, design-gap): rename `PipelineWorkItem` → `WorkItem`.
  Rev 1 said keep the old name. The chat's design uses `WorkItem`, and no
  code exists yet. Confirm.
- **F-9** (open, dev, design-gap): multi-change `SaveAsync` → several
  PATCHes. Unverified: whether PATCH returns the new `version`
  (token chaining) and whether a partial failure mid-sequence leaves a
  half-applied item. Verify against the live plugin before T10. The
  fallback is one change per save.
- **F-10** (open, dev, design-gap): unverified whether Claude Code
  subagents can each be scoped to a different MCP server entry (per-role
  tool lists). Verify before T12.
