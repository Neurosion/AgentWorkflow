---
id: AGENTWF-US-001
title: Build C# stdio MCP workflow-enforcement server over normalized work-item stores
status: test-planned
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
Direction and Tasks redone; Test Plan redone (qa). qa goal-alignment
2026-09-26: failed (F-36, F-37); F-38, F-39 non-blocking. Re-architected
2026-09-26: first F-36–F-38 set resolved. qa re-check 2026-09-26:
passed; F-40–F-42 non-blocking.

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
  item my review stage acts on, so that findings are fixed and verified
  one by one.
- As the maintainer, I want one review child item per reviewer role under
  a story, so that reviewers claim, pass and re-review independently and
  the story finishes only when every review has passed.
- As the maintainer, I want to choose per review stage whether findings are
  child items or records on the review activity, so that light workflows
  don't pay for per-finding items.
- As a pipeline agent, I want `raise_flag` to create the flag as its own
  child item, so that each flag is routed and resolved on its own lifecycle.
- As an agent working a child item, I want the parent sections my stage
  declares in my context, so that I see direction and plan without reading
  the whole parent.
- As the maintainer, I want a transition to declare effects that set
  built-in fields (state, assignee, priority) on the item or its related
  items from expressions, so that
  process rules (e.g. re-review all on revision) are configuration, not
  server code (F-56).
- As a human, I want to assign an item to a role, by hand in the store or
  via `assign`, so that I direct which role picks it up (F-50).
- As a pipeline agent, I want `claim_next` to prefer items assigned to my
  role and skip items assigned to other roles, so that human direction is
  honored while the lease still gives exclusivity (F-50).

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
  typed (non-legacy) parent concurrently, then both succeed.
- Given a legacy parent (no `type`) with embedded children C1, C2, when two
  agents claim or submit C1 and C2 concurrently, then exactly one succeeds
  and migrates the parent family; the other gets `precondition-failed` with
  nothing written; when it retries, then it succeeds on that child's migrated note
  (F-38).
- Given a legacy embedded child, when any write (claim included) is made to
  it, then the parent family is migrated first and the write lands on the
  child's own note; the legacy note's children are never written in place.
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
  child task isn't in a dependency-satisfying state, a child finding is
  non-terminal, or any child review item isn't `passed`, then it is
  rejected naming each offending child.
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
  then N child items of the finding type are created under the item the
  review stage acts on (sample: the review child, not the story), each in
  its initial state, with the review activity, in the same operation.
- Given `child-items` mode, when one finding moves through its type's
  transitions (e.g. fixed, verified), then its siblings and the review
  activity are unchanged.
- Given `activity-records` mode and an accepted review submit with
  findings, then findings are stored as records on the review activity, no
  child item is created, and the activity stays unresolved until a stage
  that declares it resolves that activity kind is accepted.

Review children (sample; F-51, F-54, F-55)
- Given the sample definition, when the architect's planning submit omits
  a child of any declared review type, then the story's move to
  `test-planned` is rejected naming the missing type, and nothing is
  written.
- Given a story with review children, when the story isn't `in-review`,
  then no review child is ready; when it is, then each review child is
  claimable only by its own reviewer role, and each is claimed and
  submitted independently of the others.
- Given a review child submitted `clean` with no open finding, then it
  moves to `passed`; given `findings`, then it moves to
  `changes-requested` with the findings as its children, and the story
  stays `in-review` with derived `needs-revision` true.
- Given a review child in `changes-requested`, when its last finding
  reaches a terminal state, then that review returns to `pending` for the
  same role by rollup, with a transition record.
- Given no effect declared on the revision trigger (sample:
  `findings-resolved`; re-review `failing-only`), when a review reopens,
  then only that review returns to `pending`; passed reviews stay
  `passed`.
- Given re-review `all` expressed as a transition effect on the revision
  trigger (selector `siblings`, review types, state class `passed`; set
  `status` = `pending`), when a review reopens, then every sibling review
  in a `passed`-class state moves to `pending` in the same submit, each
  with a transition record, and the story's gate rejects its move until
  they pass again (F-55 as an instance of F-56).
- Given a review child with a non-terminal finding, when it is submitted
  toward `passed`, then it is rejected naming the finding.

Transition effects (F-56)
- Given a transition, then it may declare zero or more effects, each = a
  target selector (`self` | `children` | `siblings` | `parent`, optionally
  filtered by type and state class) + field assignments whose values are
  expressions over the item, its parent, its children and the submitted
  output.
- Given an accepted submit whose transition declares effects, when
  applied, then each matching target's fields are set to the evaluated
  values in the same submit, targets before the item (child-first,
  item-last); a selector matching no item is a no-op.
- Given an effect, then it sets only built-in fields: `status`,
  `assignee`, `priority`; `id`, `type`, `parent` are readable in
  expressions, never settable (custom fields deferred, F-58).
- Given an effect setting `status` on a target, when applied, then the
  target moves only through a declared transition `current → value` whose
  roles include `effect`, and the server writes that target's transition
  record (trigger, cause = triggering item); the effect never writes it.
- Given an effect setting a literal `status`, when loaded, then for every
  filtered type and selected state an `effect` transition to that value
  exists, else load fails naming effect, type and state.
- Given an effect-evaluated `status` with no declared `effect` transition
  from the target's current state, when submitted, then the submit is
  rejected naming target and field, and nothing is written.
- Given a transition out of a terminal state, when loaded, then its roles
  must be exactly `[effect]`, else load fails; no agent or human submit
  leaves a terminal state (F-58).
- Given a transition whose roles include `effect`, when loaded, then it
  declares no effects and no `when`, else load fails; no stage owns
  `effect`.
- Given an effect target leased by another agent, when the effect
  applies, then it is written and its lease released; the holder's next
  write on it fails with an error naming the lost lease, and it must
  re-claim (F-58).
- Given an effect assigning lease/owner/lease-expiry, transition history,
  or any other non-settable field, when loaded, then load fails naming
  the effect and field.
- Given an effect with target `self`, when loaded, then it may not set
  `status` or filter by type/state, else load fails.
- Given two effects setting the same target field to different values,
  when submitted, then the submit is rejected and nothing is written.
- Given a planned submit where any target, the item, or a parent would
  end in a state its gates block, then the submit is rejected and nothing
  is written.
- Given an effect naming an undeclared type, state class or field, an
  expression that doesn't parse, or an operator outside the allowlist
  (initially: variable reference, literals, if, comparisons, and/or), when
  loaded, then load fails, each error reported.
- Given an effect whose value evaluates to a type the field doesn't accept
  (e.g. an undeclared state), when submitted, then the submit is rejected
  with that reason and nothing is written.
- Given a submit with several effect targets where a later target write
  fails (e.g. stale token), then the caller gets that failure naming the
  failing target and listing targets already written; those targets stay
  written; nothing on the triggering item (state, transition record,
  output, lease release) is written.
- Given targets written by an effect whose triggering item was not
  committed, when reconcile runs, then it reports `uncommitted-effect`
  per such target, naming target and cause item.
- Given a partially applied submit, when re-submitted, then only targets
  still matching the effect's filters change (moved targets are skipped).
- Given the server, then no process-specific effect exists in code (fitness
  test: effect behavior is only what the definition declares).

Assignment (F-50)
- Given an item, then it may carry an `assignee` naming a role; it is
  settable by hand in the store or by `assign(item, assignee)`.
- Given `assign(item, role)` by a human, when the role owns a stage of the
  item's type, then `assignee` is set in one token-checked write; state
  and lease unchanged; null/blank unassigns.
- Given `assign` with a role owning no stage of the item's type, or
  `rollup`/`effect`, then it is rejected, nothing written.
- Given a hand-edited `assignee` naming an invalid role, when reconcile
  runs, then it reports warning `unknown-assignee` (non-blocking;
  `assign` can fix it).
- Given an effect setting `assignee`, then the same validity rule
  applies; invalid → submit rejected, nothing written.
- Given an agent role session, when tools are listed, then `assign` is
  absent; when called anyway, then it is rejected as `role-denied` and
  nothing is written.
- Given `claim_next(role)` with ready items assigned to that role and
  ready unassigned items, then an assigned item is claimed first; the
  existing order applies within each group.
- Given a ready item assigned to another role, when `claim_next(role)` is
  called, then it is skipped, and appears in `no-ready-task` with reason
  naming its assignee.
- Given unassigned items, then claiming behaves as without assignment.
- Given an assigned item leased by one agent of the role, then another
  agent of the same role can't claim it until the lease expires, then can
  (assignment never grants exclusivity).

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
- Given a create for an id whose note exists when the create's MOVE
  checks the target (hand-made note, or a migrator acting after its
  successor finished), when written, then it fails `already-exists` and
  the existing note is unchanged (no overwrite, no append).
- Given a migrator whose `migration` marker lease a successor took over,
  when it next writes a migrated child, then its token-checked marker
  renewal fails and it makes zero further writes.
- Given a foreign create landing at the same path inside one MOVE's
  check-then-rename window, then no overwrite guarantee is made: accepted,
  detection-only residual (create nonce verify, when observable), pending
  the F-9 live check of rename-onto-existing.
- Given any delete, then it targets only a temp note the server itself
  created; item notes are never deleted.
- Given the Obsidian adapter, then (fitness test) it never sends `PUT`;
  edits are `PATCH` with `targetType`/`target`/`operation` and a real
  `ifMatch`; `POST`/`MOVE` occur only in create; `DELETE` only on temp paths.
- Given a caller-supplied concurrency token that is stale, when writing,
  then the write fails `PreconditionFailed`, nothing is written, and the
  server makes exactly one write attempt (never retries a caller's write).
- Given a child create whose caller supplied no token for the parent
  (e.g. `raise_flag`), when the parent's child-id counter PATCH hits a
  stale token, then the server re-reads and retries that counter PATCH
  only, up to a configured bounded attempt count with jittered backoff; no
  attempt changes anything on the parent except the counter.
- Given a child create on a legacy parent (or legacy embedded child), when
  reserving the id, then the family is first migrated under the
  `migration` marker lease (per the legacy-migration ACs; not a counter
  retry), and the counter reservation then runs on the migrated parent
  note with its post-migration token; a live marker or marker 412 counts
  as a stale counter token for the token-less retry above.
- Given that counter retry exhausts its attempts, then the call fails
  `PreconditionFailed` and no child note is created.
- Given any write other than that counter reservation (and the
  migration it may be preceded by), then the server performs no
  automatic retry.

Structure
- Given the solution, then projects are `AgentWorkflow.Domain`,
  `.Application`, `.Infrastructure`, `.Mcp`, `.Tests` in `AgentWorkflow.slnx`.
- Given layer rules: Domain → nothing; Application → Domain;
  Infrastructure → Application, Domain; Mcp → Application, plus
  Infrastructure as composition root only. A fitness test enforces this.
- Given rollout order, when tools ship, then read-only tools ship before any
  write/enforcement tool.
- Given the sample definition, then it declares story, task, finding,
  flag and one review type per reviewer role (`code-review`,
  `security-review`), with parent→child pairs story→task,
  story→finding, task→finding, story→each review type, each review
  type→finding, any→flag, and at least one review stage in each feedback
  mode.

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
              satisfies-siblings: true},
             {name: obsolete, kind: terminal},
             {name: awaiting-human, kind: park}]
    transitions:
      - {from: backlog, to: in-review, trigger: submitted, roles: dev}
      - {from: in-review, to: done, trigger: approved, roles: code-reviewer}
      - {from: in-review, to: backlog, trigger: changes-requested,
         roles: code-reviewer}
      - {from: [backlog, in-review], to: obsolete, trigger: obsoleted,
         roles: [dev, code-reviewer]}
    stages:
      - {state: backlog, role: dev, parent-states: in-progress,
         parent-projection: [Technical Direction, Test Plan],
         output: {resolves: review-pass}}
      - {state: in-review, role: code-reviewer,
         review: {feedback: activity-records}}
  finding:
    id-suffix: R
    initial: open
    states: [open, fixed,
             {name: verified, kind: terminal, satisfies-dependencies: true,
              satisfies-siblings: true},
             {name: wont-fix, kind: terminal},
             {name: awaiting-human, kind: park}]
    transitions:
      - {from: open, to: fixed, trigger: fixed, roles: dev}
      - {from: fixed, to: verified, trigger: verified, roles: code-reviewer}
      - {from: fixed, to: open, trigger: reopened, roles: code-reviewer}
      - {from: fixed, to: wont-fix, trigger: wont-fix, roles: code-reviewer}
    stages:
      - {state: open, role: dev, parent-projection: [Technical Direction]}
      - {state: fixed, role: code-reviewer}
  flag:                          # no stage → not claimable, no park
    id-suffix: F
    initial: open
    states: [open,
             {name: resolved, kind: terminal, satisfies-dependencies: true},
             {name: superseded, kind: terminal}]
    transitions:
      - {from: open, to: resolved, trigger: resolved, roles: human}
      - {from: open, to: superseded, trigger: superseded, roles: human}
children:
  - {parent: story, child: [task, finding]}
  - {parent: task, child: finding}
  - {parent: "*", child: flag}
rollups:
  gates:                         # F-36/F-37: state classes, per child type
    - {parent: story, to: done, child: task,
       all-in: {class: satisfies-dependencies}}
    - {parent: story, to: done, child: finding, all-in: {class: terminal}}
    - {parent: story, to: [obsolete, cancelled], child: [task, finding],
       all-in: {class: terminal}}                                 # F-33
    - {parent: story, to: test-planned, child: task, all-in: backlog, min: 1}
  advances:
    - {child: task, states: {class: satisfies-dependencies}, parent: story,
       trigger: tasks-complete}
derived:                         # story
  - {name: reviewed, state: in-review,
     when: [{activity: review-pass, outcome: clean},
            {child: finding, none-in: {class: non-terminal}}]}
  - {name: needs-revision, when: [{child: finding, any-in: {class: non-terminal}}]}
  - {name: needs-revision,
     when: [{activity: review-pass, outcome: findings, unresolved: true}]}
```

Parts
- `ItemTypeDefinition(Name, IdSuffix?, Initial, States, Transitions, Stages,
  DerivedRules, HasFileScope)`. `Park` = its single park state. `Initial`
  non-null (loaded shape); nullable only in T7's YAML DTO, where a missing
  `initial` fails load.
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
- `StateSelector` (closed VO, F-36/F-37): `States(StateName[])` |
  `Class(StateClass)`. `StateClass` (closed): `terminal` | `non-terminal`
  (park included) | `park` | `satisfies-dependencies` |
  `satisfies-siblings`. `Resolve(ItemTypeDefinition) → StateName set`,
  per child type at evaluation, so rules survive state renames/additions.
  Prefer `Class`; `States` only for a state with no class (e.g. initial
  `backlog`).
- `GateRule(ParentType, To, ChildTypes, Quantifier, Selector, Min = 0)`.
  `Quantifier` (closed VO): `all-in` | `any-in` | `none-in`. Each child is
  tested against the selector resolved in its own type. Gates count
  direct committed children only; `Min` blocks the vacuous pass (sample: a
  story can't leave `architected` without tasks).
- `AdvanceRule(ChildType, Selector, ParentType, Trigger)`. Fires only when
  ≥ 1 child of the type exists and all are in the selector.
- `DerivedStateRule(Name, State?, Conditions)`: holds iff every condition
  holds; several rules sharing a name are OR'd. `DerivedCondition` =
  `Activity(kind, outcome, unresolvedOnly)` (latest of that kind) |
  `Children(type, Quantifier, Selector)`. Sample (story): `reviewed` =
  in-review ∧ latest review-pass clean ∧ findings none-in `non-terminal`;
  `needs-revision` = findings any-in `non-terminal` (open, fixed or
  parked), or latest review-pass `findings` unresolved. A `fixed` finding
  thus reads `needs-revision` until verified/wont-fix (AC Derived 1:
  "non-terminal"). The YAML above shows the model; the sample's story
  review flow is Review children (F-51).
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
  `id-suffix` (ASCII letters only, unique case-insensitively, so
  `<parent>-<suffix><n>` parses one way and filenames don't collide on
  case-insensitive vaults). `ParentStates` are states of a type allowed as parent.
- Rollups/derived: types declared; the pair is allowed; a `States`
  selector needs exactly one child type and states of that type (mixed
  child list → load fails, F-37); a `Class` selector resolving empty for
  any listed child type fails load (names type + class); each advance trigger has ≥ 1 transition on the parent type
  whose roles include `rollup`; no stage role is `rollup`; `Min ≥ 0`.
- Derived rules: `State` declared in the item type; activity kinds
  emitted by some stage (Rev 5 rule).
- A stageless type (sample flag) has no park and isn't claimable; its
  transitions need role only (lease applies to stage states).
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
- Dependencies are plain `depends-on` item ids. Sibling dependency: both
  items have a parent and it is the same. Any other (different parents,
  or either top-level) is an item dependency (AC Claiming 3, F-42).
- Deleted: `PipelineTask`, `Flag`, `TaskDependency`, `TaskId`, task/flag
  commands and changes, `TransitionRecord.Task`, `Activity.Task`.

### Policy (`D/Policy/`)

- Every lookup goes through `def.TypeOf(item.Type)`; missing or undeclared
  type → `undeclared-type`.
- `ItemContext(Item, Ancestors, Children, StoreReport)`: pre-fetched by
  the use case, so policy stays sync and pure. `Parent` = `Ancestors[0]`
  (none → null). `StoreReport` = the item read's store warnings, surfaced
  by `Reconcile`. `GuardContext` carries it.
- `HierarchyOptions.MaxDepth`: default 8; bound from config at T10.
- `Evaluate(def, ctx, actor, trigger, output, now)`: role, lease (stage
  states only), `when`, gate rules for the target (selector resolved per
  child type), then guards; accumulates. A gate miss is
  `rollup-blocked`, one per offending child (target = child id, message =
  child state + rule), or one naming `Min`.
- `EvaluateAdvance(def, parentCtx, now) → TriggerName?`: role `rollup`,
  lease skipped; gates and guards still apply.
- `PermittedTriggers(def, ctx, actor, now)`: takes `ItemContext`;
  type-scoped; gate rules apply to transitions without `when` (a trigger
  whose gate fails isn't listed).
- `WorkflowPolicy.CheckReadiness(def, stage, ctx, deps, actor, now,
  HierarchyOptions) → Violation[]` (replaces `TaskReadiness`): state =
  stage state; no foreign live lease; parent state ∈ `ParentStates` when
  declared (wrong state/stage/parent state → `not-ready`); each non-sibling
  `depends-on` of the item and its ancestors is at a
  `satisfies-dependencies` state of its own type; each sibling dependency
  is at a `satisfies-siblings` state (F-34); a missing dep is unmet; an
  unflagged terminal dep → `dependency-unmet` naming the state; a blocking
  reconcile makes it not ready.
- `Reconcile(def, ctx) → ReconcileReport`:
  - Blocking: `undeclared-type`; `undeclared-state` (not in its type);
    `unreachable-state` (last `to` ≠ state; undeclared step; chain break
    `records[i].From ≠ records[i-1].To`; park/decision mismatch);
    `illegal-child` (parent missing, pair not allowed, >1 parent value:
    reader contract, T9 — `Parent` = first value, each extra value emitted
    as a `parent` relation, which reconcile flags);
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
    no/unknown id → new `ChildDraft` (id reserved later); known id → update only
    if its `Origin.Stage` is this stage and it's in its type's initial
    state, else `rejected`. Type not in `Output.Children` →
    `schema-invalid`.
  - Review stages: `outcome` + `findings`. `findings` with none, or `clean`
    with some → `schema-invalid`. Appends the review activity;
    `ChildItems` → finding children; `ActivityRecords` →
    `Activity.Findings`. Finding shape per mode: `ChildItems` = child-entry
    fields minus `id` (`title`, `scope?`, `depends-on?`, `sections?`);
    `ActivityRecords` = `{title, text}`.
  - Wire keys (`activities`, `relations`, `children`, `outcome`,
    `findings`, `kind`, `note`, `id`, `title`, `scope`, `depends-on`,
    `sections`) are consts in one `OutputKeys` (T5 review).
- `Derive(def, ctx)`: evaluates rule conditions incl. children.
- `ChildIds.Start(suffix, counter?, existing) → n` = max(counter ?? 1,
  max existing n + 1) over committed, uncommitted, legacy children;
  `ChildIds.Format(parent, suffix, n) → <parent>-<suffix><n>`. Used by
  the allocator (Id allocation); never reused.
- Applier emits new children as `ChildDraft` (no id); `Materialize(id)` →
  `WorkItem.Create(..)` once ids are reserved.
- Guards: `sections-present`, `fields-present` kept; `all-tasks-at`
  deleted (gates + advances replace it).

### Operations (Application)

Single note (claim, ask, answer, submit without children): one read →
policy → one save, as Rev 5.

Several notes (submit creating/updating children; rollups):
1. Read item + `ItemContext` (item token t0); policy + applier → plan
   (new children as id-less drafts); `OperationId` from
   `IOperationIdSource` (injected; deterministic in tests).
2. New children only: reserve ids on the item (Id allocation) with
   `expected: t0` → t1. 412 → `precondition-failed`, nothing written, no
   retry (the plan is stale).
3. Save new children (`expected: null` = create-if-absent) and updated
   children (their own tokens), each carrying `Origin(op, stage)`. Create
   fails → item not saved; reserved numbers stay gaps.
4. Save the item with t1 (else t0): state, sections, activities and the
   record with `op` = commit. 412 → new children stay uncommitted: blocking
   on themselves, ignored by gates, ids never reused; the result lists them.
5. After commit: re-read the item's parent and siblings, `EvaluateAdvance`,
   save the parent with its fresh token. Effects (F-56): targets saved
   between 3 and 4; step 5 becomes the rollup cascade (Transition effects). 412 or rejection → the child write
   stands; the parent's reconcile shows `unfired-rollup`.
- Re-reading after commit means the later of two concurrent sibling
  commits sees both, so a race can't lose the fire; a double fire loses on
  the parent token.
- Not atomic across notes (BA constraint); no auto-retry anywhere except
  token-less id reservation (F-45).

`raise_flag(item, category, text)`: reserve one flag-suffix id on the item
(`expected: null`, retried) → create the flag child (no `Origin`;
self-committed). The item's only write is `next-child`; state and lease
unchanged (AC Flags 1). Create collision → `precondition-failed`.

`claim_next(role)` (role = session role, else `role-denied`):
1. Held: query `owner == actor` → an item in a stage state of the role →
   return it and renew (own expired, unstolen counts).
2. Candidates per stage, definition order: query `type == T ∧ status ==
   stage.State`; load context + deps; `WorkflowPolicy.CheckReadiness`.
3. Order: top-level items by own `priority`; children by parent `priority`
   (unset last), then natural child-id order. F-50: assigned-to-role
   group first (Assignment).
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
  (legacy). `ReconcileReport` moves to Primitives. `ReconcileReport` and
  `StoreReport` are identical → unify after T9 (T19).
- Multi-hop (ancestors, descendants) and aggregation stay
  `not-supported`. Use cases walk parents by `GetAsync` up to `MaxDepth`
  and count children in memory.

### Id allocation (F-45)

Plugin MOVE is check-then-rename: two creates of one path can both land,
the later overwriting the earlier. Prevention = no two creates ever target
one path; ids are reserved on the parent first.

```csharp
// D/Persistence. expected set → one attempt, stale → precondition-failed;
// null → adapter reads the current token.
public interface IChildIdAllocator
{
    Task<Outcome<ChildIdBlock>> ReserveAsync(WorkItemId parent,
        IReadOnlyDictionary<string, int> countBySuffix, ConcurrencyToken? expected, CancellationToken ct);
}
public sealed record ChildIdBlock(IReadOnlyDictionary<string, int> FirstBySuffix, ConcurrencyToken ParentToken);
```

- Counter: parent frontmatter `next-child: {<suffix>: <n>}` = next
  unreserved number per `id-suffix` (e.g. `{T: 18, F: 46}`). Per suffix,
  so legacy `-T`/`-F` numbering continues unchanged.
- Initial / every reserve: start = `ChildIds.Start` = max(counter, max
  existing child n + 1), existing = `ChildOf(parent)` ∪ legacy embedded
  (T9 reader). Covers new parents (→ 1), legacy parents (no counter) and
  hand-created children; no seeding pass.
- Obsidian adapter: GET version + note → query children → one PATCH
  `replace` `next-child` (whole object) with `ifMatch`. Block = `[start,
  start + count)`. Writes the counter only; legacy notes stay legacy.
- Retry (`A/Ids/ChildIdReservation`): only when `expected` is null
  (`raise_flag`). 412 → re-read + retry; `IdAllocationOptions.MaxAttempts`
  (default 5), full-jitter backoff `BaseDelay` 50 ms ×2 per attempt, cap
  `MaxDelay` 1 s; `TimeProvider` + injected `Random`. Exhausted →
  `precondition-failed` naming parent + attempts. Validation: attempts
  ≥ 1, 0 < base ≤ max.
- With `expected` (submit): single attempt; its new token is the commit
  token (F-9 chaining).
- Order: reserve (parent PATCH) → create (temp POST + MOVE) → rest.
  Create fails after reserve → numbers are gaps, never reused; the counter
  bump carries no workflow meaning (not a commit marker, not a record).
- Legacy target (F-47; F-32, F-38): reserving on a legacy note or one of
  its embedded children migrates that family first (Legacy format steps
  1–4, under the `migration` marker lease), then reserves on the target's
  own note with the post-migration token. `MigratingChildIdAllocator`
  (T16) decorates the T18 allocator; undecorated, a legacy target →
  `legacy-format`, zero writes. Live marker / marker 412 →
  `precondition-failed` (token-less: retried like a 412). With `expected`
  (submit): migrate, then `precondition-failed` (plan tokens stale;
  re-submit hits the migrated notes). Normally unreachable: the claim
  that precedes submit already migrated. Migrated children keep ids
  F1…Fn, so start = n + 1 unchanged.
- Cost (accepted with F-45): every child create bumps the parent token, so
  a concurrent parent save (its claim/submit) fails `precondition-failed`.
- Root items: the server never creates them (no create tool, no AC). Ids
  come from whoever creates the note (human / BA tooling). A future
  root-create tool needs its own allocator (e.g. a per-project counter
  note) — design then.
- Overwrite guarantee (F-48), precise:
  - Note already at the target path when MOVE checks → 409 →
    `already-exists`, untouched. Covers hand-made notes created before
    the create and a migrator acting after a successor finished.
  - Migrator ownership: before each step-2 write, renew the marker
    (PATCH `migration.expires`, ifMatch = its chained parent token). A
    successor's marker PATCH changed the token → 412 → stop, zero further
    writes. Step-2 "differs" PATCHes are token-checked on the child note.
  - Residual (true): a foreign create landing at the same path inside
    one MOVE's check-then-rename window: a hand/foreign-tool note, or a
    migrator paused > `LeaseDuration` between its renewal and its next
    MOVE racing its successor's MOVE of that child. Whether rename then
    overwrites is the F-9 live gate (Obsidian rename-onto-existing). If it
    does, the nonce verify catches it only when the loser re-reads after
    the winner's rename.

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
  [{from, to, role, actor, at, op}]`, `decisions: [..]`, `tags`,
  `next-child: {suffix: n}` (Id allocation), `migration: {op, expires}`
  (Legacy format), `aw-create-nonce` (F-43).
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
- Nonce (F-43): temp note carries `aw-create-nonce`; after MOVE re-read,
  mismatch → `already-exists`. Detection only: it can't prevent an
  overwrite, and one landing after the verify goes unseen. Prevention is
  Id allocation. No reconcile check: the nonce has no second copy in the
  store to compare against.
- Temp notes: `ObsidianOptions.TempFolder` (default `_agentworkflow/tmp`, F-44),
  `TempNoteMaxAge`, `TempSweepInterval`. Validator (F-41), on normalized
  paths: `TempFolder` non-empty, TP-69 path rules; rejects `TempFolder` =
  `NotesFolder` and `NotesFolder` inside `TempFolder`. A subfolder of
  `NotesFolder` (incl. default under root `""`) is valid: notes are flat,
  so nothing below `NotesFolder` is a note. Sweep runs before the first
  create per process and then at most once per interval: list
  `TempFolder`, `DELETE` entries whose name ticks are older than
  `TempNoteMaxAge`; 404 ignored. Reads and queries drop anything not
  directly in `NotesFolder` (`TempFolder` entries included).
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
- Legacy children are read-only in place (F-38): any write to one
  (claim included) migrates the parent family first (steps below), then
  applies to the child's new note. Residual: two concurrent writes on
  siblings of one legacy parent → the second fails step 1
  (`precondition-failed`, no retry); its re-claim hits the migrated notes
  and succeeds. AC Types 6 holds from the first write on; one-time window
  per legacy parent.
- Link bullet `- [[<id>]]` under `## Tasks`/`## Flags` (half-migrated
  note: step-4 section PATCH done, `type` not yet set; F-40) → not
  embedded, not unparseable; that child comes from its note (`parent` =
  this item). Link to a missing note, or to a note whose `parent` isn't
  this item → blocking `legacy-unparseable`. A section may mix shapes
  (only one of the two sections replaced).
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
   Live `migration` marker (`expires` > now) → `precondition-failed`,
   nothing written. Else PATCH `migration: {op, expires = now +
   MigrationOptions.LeaseDuration}` with ifMatch = expected → t1 (F-45:
   serializes migrators; deterministic child ids never race). 412 →
   `precondition-failed`, nothing else written.
2. Each embedded child: renew the marker (PATCH `migration.expires`,
   ifMatch chained; 412 → stop, F-48), then `CreateNoteAsync`.
   `already-exists` → read it;
   equal → skip; differs → token-checked PATCH to match the embedded entry (the
   embedded entry is truth until step 4 commits).
3. Verify-read every child note against its embedded entry.
4. Parent (ifMatch = latest chained token): replace `## Tasks`/`## Flags` with
   `- [[<child-id>]]` link lists, then set `type` last = commit marker.
5. Apply the original change set to the parent (fresh token) or to the
   child's new note.
- Embedded data is removed only after every child note is verified. A
  failure before step 4 leaves the parent legacy, body intact (marker
  only; it expires, re-run proceeds); between the
  two step-4 PATCHes the child notes are already readable via the union.
  Re-running is idempotent: on a half-migrated note step 2 sees only the
  still-embedded children; step 4 link list = link bullets ∪ migrated ids.
- Marker stays after commit (T9 mapper ignores it). `LeaseDuration`
  default 5 min, validated > 2 × `ObsidianOptions.Timeout`. Residual: a
  migrator paused past its lease between renewal and MOVE (Id allocation
  › Overwrite guarantee, F-48).
- Id reservation on a legacy target goes through this migration first
  (Id allocation › Legacy target, F-47); mid-migration it meets the live
  marker → `precondition-failed`. Any other parent write mid-migration →
  step 4 412; re-run after marker expiry completes. Reserved ids start
  above embedded ids, so they never collide.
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
- Human: `answer_decision(item, answer)`, `assign(item, assignee?)`
  (F-50).
- No agent-visible status/owner/section/relation writes.
- Blank flag/decision text → `schema-invalid` before domain commands
  (F-27).

### Workflow definition source

- YAML adapter; `workflow.schema.json` (embedded) validates on load; path
  from `IOptionsMonitor<WorkflowOptions>`.
- Sample `samples/kanban.workflow.yaml`: story (vault pipeline states),
  task, finding, flag, one review type per reviewer role (`code-review`,
  `security-review`; Review children); pairs story→{task, finding,
  code-review, security-review}, each review type→finding, task→finding,
  *→flag; review types `child-items`, task review `activity-records`;
  gates and advances as above + Review children (F-33 via gates; class
  selectors, F-36/F-37); per-type `awaiting-human` park with a `human`
  `answer` (flag: stageless, no park); `reviewed`/`needs-revision` rules;
  per-stage schemas under `samples/schemas/`.
- Mermaid export: one state diagram per type + one type-hierarchy graph.
- Tracker-native definitions later; legal moves = tracker ∩ ours.

### Review children (F-51)

No Domain change: sample config over existing output maps,
`parent-states`, gates, advances, derived rules (T7). A stage has one
role, so one review type per reviewer role fixes the reviewer.

- Review type (sample: `code-review` `CR`, `security-review` `SR`; bodies
  identical except `id-suffix` and stage `role`; the reader rejects YAML
  aliases, so bodies are duplicated):
  - states: `pending` (initial), `changes-requested`, `{passed: terminal,
    satisfies-dependencies}`, `{obsolete: terminal}`, `awaiting-human`
    (park).
  - stage `pending`: role = the reviewer, `parent-states: in-review`,
    `parent-projection: [Acceptance Criteria]`, `review: {feedback:
    child-items}`, `output-schema: schemas/review-pending.json` (replaces
    `story-in-review.json`).
  - transitions: `pending → passed` (`approved`, reviewer, `when: clean`);
    `pending → changes-requested` (`changes-requested`, reviewer, `when:
    findings`); `changes-requested → pending` (`findings-resolved`,
    `rollup`); `[pending, changes-requested] → obsolete` (reviewers,
    architect, human); `answer`.
- Creation: the architect's `defined` submit declares one child per review
  type beside tasks (`output.children: [task, code-review,
  security-review]`; `story-defined.json` requires each). Gate per review
  type `{parent: story, to: test-planned, child: <type>, all-in: pending,
  min: 1}` rejects a plan missing one. `parent-states: in-review` keeps
  them unclaimable until the story enters review. No submit enters story
  review (`tasks-complete` is a rollup), so literal create-on-entry needs
  a Domain change (alternative below).
- Parallel: each review child = own note, token, lease; reviewers claim
  and submit independently.
- Findings: children of the review item (`child-items` creates under the
  item the stage acts on). `parent` is the link; no extra relation. Per
  review finding set drives re-review.
- Finding type (sample): `open` (stage dev, no parent projection: parent
  = review, no sections) → `fixed` (terminal, satisfies both) by dev;
  `open → wont-fix` (terminal) by human. `verified` and the `fixed`
  code-reviewer stage dropped: verification = the owning reviewer's
  re-review (a code reviewer verifying security findings is wrong-role).
- Rejection → dev: `findings` → review `changes-requested` + N finding
  children, dev-claimable at once. Story stays `in-review`, derived
  `needs-revision`. Story `in-review` stage and its reviewer transitions
  (`review-passed`, `changes-requested`) removed.
- Re-review = reopen, not fresh: advance per review type `{child: finding,
  states: {class: terminal}, parent: <type>, trigger: findings-resolved}`
  returns it to `pending` once all its findings are terminal; the same
  role re-claims. Old findings stay terminal, so a later round's findings
  gate alone. Fresh children would need round scoping in every rule.
  Passed reviews are not rerun (Decide).
- Gates: per review type `{parent: <type>, to: passed, child: finding,
  all-in: {class: terminal}}`; story → `done` + `{child: [code-review,
  security-review], all-in: {class: satisfies-dependencies}}`; F-33 gate
  child list + review types.
- Story derived: `reviewed` = `in-review` ∧ each review type all-in
  `{class: satisfies-dependencies}`; `needs-revision` + one rule per review
  type (any-in `changes-requested`). Existing finding rules stay (direct
  story findings: hand-made, legacy).
- `in-review → done` stays human `approved` (pipeline: human confirms);
  the gate enforces all reviews passed.
- Task review unchanged (code-reviewer, `activity-records`);
  `security-reviewer` dropped from task `changes-requested` (security
  review is per story).
- Add a reviewer: copy the type; add it to pairs, architect output +
  schema, `test-planned` gate, advance, `passed` gate, derived rule +
  `reviewed` condition, `done`/F-33 gate lists.
- Alternative (Decide; new Domain task after T5, before T17, M2):
  `SpawnRule(ParentType, State, ChildTypes)` under `rollups.spawns`; a
  transition entering `State` from another state (not `answer`) plans one
  `ChildDraft` per type (title `<type> <parent id>`, `Origin(op,
  State)`); T17 applies it on submit and rollup paths. Drops the
  architect output/schema and `test-planned` gate per reviewer.

### Transition effects (F-56)

Generic; code names no field value, type or state. Replaces nothing
hardcoded (below).

```yaml
transitions:
  - {from: changes-requested, to: pending, trigger: findings-resolved, roles: rollup,
     effects:
       - target: siblings            # self | children | siblings | parent
         types: [code-review, security-review]   # optional; scalar-or-list
         states: {class: satisfies-dependencies}  # optional StateSelector
         set: {status: pending}       # field → JsonLogic (literal here)
  - {from: passed, to: pending, trigger: rereview, roles: effect}  # on each target type
```

Model (`D/Workflows/`)
- `TransitionDefinition.Effects: EffectDefinition[]` (default empty).
- `EffectDefinition(EffectTarget Target, ItemTypeName[] Types,
  StateSelector? States, IReadOnlyDictionary<ItemField, IValueExpression>
  Set)`. `EffectTarget` closed VO: `self` | `children` | `siblings` (same
  parent, not self) | `parent`.
- `ItemField` closed VO = settable fields: `status` (`StateName`),
  `assignee` (`RoleName?`, F-50), `priority` (`int?`). Readable in
  expressions, never settable: `id`, `type`, `parent`. Everything else is
  not a field (lease/`owner`/`lease-expires`, transitions, decisions,
  activities, sections, relations, scope, title, origin, `next-child`,
  `migration`, `aw-create-nonce`): load fails naming it.
- Custom frontmatter fields: deferred (Decide). Adding one = new
  `ItemField` + `WorkItem` command; engine unchanged.
- `IValueExpression` (port, D/Workflows): `JsonNode? Evaluate(JsonObject
  data)`. Domain stays package-free (`System.Text.Json` is BCL; already
  used by `OutputApplier`).
- Reserved role `effect` (`WorkflowRoles.Effect`): fires target status
  changes. A status effect moves a target only through a declared
  transition `current → value` whose roles include `effect`; its trigger
  is recorded. Keeps reconcile's "every step is declared" rule whole.

Evaluator (`I/Workflows/`)
- json-everything `JsonLogic` package (same family as JsonSchema.Net;
  `dotnet add`, unpinned). Medium confidence on its current API; swap is
  adapter-local.
- `JsonLogicExpressionCompiler` at load: parse; walk the rule tree and
  reject any operator ∉ `WorkflowOptions.ExpressionOperators` (default:
  `var`, `if`, `==`, `!=`, `===`, `!==`, `<`, `<=`, `>`, `>=`, `and`,
  `or`); `var` roots ∈ {`item`, `target`, `parent`, `children`,
  `siblings`, `output`}; depth ≤ the YAML pre-scan limit. Own walk, not
  the library registry, so allowlist holds across library versions.
  Options validation: operators ⊆ those the adapter supports.
- `JsonLogicExpression : IValueExpression`. YAML scalar → literal.
- Rejected: Domain-native mini evaluator (new parser to own and secure;
  user asked for a maintained library).

Data context (per target, built by Domain `EffectScope`)
- Item projection `{id, type, status, assignee, priority, parent}`.
- `item` = planned item (after its transition and output); `target`,
  `parent`, `children`, `siblings` = as read; `output` = submitted output
  (`{}` on rollup). All effects evaluate before any applies; effects
  don't see each other.
- No `all`/`some`/`map` yet, so `children`/`siblings` arrays are only
  indexable; widen the allowlist when a rule needs them.

Load invariants (`DefinitionInvariants` + compiler errors, all reported)
- Target `self`: no `types`/`states`; may not set `status`.
- `types`: declared; `children`/`siblings`: allowed children of the
  relevant parent type(s); `parent`: allowed parents of the transition's
  type. `states`: F-37 rules (a `States` selector needs one type).
- Field ∈ `ItemField`; each field once per effect.
- Literal `status`: for every filtered type and every state in the
  selector (all states if none), an `effect` transition to the value
  exists → else `undeclared-state`/`illegal-transition` naming effect,
  type, state.
- A transition whose roles include `effect` declares no effects (no
  effect→effect chains) and no `when`.
- Terminal exit exception: a terminal state may be left only by a
  transition whose roles are exactly `[effect]`. No stage owns `effect`.
- No effects on `ask`/`answer`.

Planning (`D/Policy/EffectPlanner`, called by the applier and by the
rollup path)
- Resolve targets from `EffectScope` (item, parent, committed children,
  committed siblings); filter by type, then selector in each target's
  own type. No match → no-op.
- Evaluate; coerce per field: `status` → declared state of the target
  type, then `WorkflowPolicy.EvaluateEffect` (role `effect`, lease
  skipped, gates on the target, guards with empty output); `assignee` →
  role owning a stage of the target type, or null; `priority` → integer
  or null. Mismatch → `rejected` naming target + field.
- Same target + field set to different values by two effects → `rejected`.
- Post-plan gate check: every planned item (targets, item, and each
  one's parent) must satisfy the gates on its planned state over the
  planned children. The plan never writes a state reconcile would block.
- All-or-nothing: any violation → `Outcome.Fail`, zero commands.
- Status change: `ApplyTransition(to, effect, actor, now, op, cause:
  item.Id)`; target lease released (Decide). `TransitionRecord.Cause`
  (`WorkItemId?`) is new.
- `SubmitPlan.EffectTargets: WorkItem[]`, ordered children → siblings →
  parent.

Write order (T17; extends Operations › Several notes)
1. Reserve ids → 2. new children → 3. updated children → 4. effect
   targets (children, siblings, parent; own tokens) → 5. item (commit).
- Target 412 or failure → stop; item unsaved; the result names the
  target and lists targets already written. Re-submit re-plans; class
  filters make effects idempotent (moved targets no longer match).
- Item 412 after target writes → targets stay changed. Reconcile warning
  `uncommitted-effect`: target's last record `op` + `cause` not on the
  cause item's records. Non-status fields: accepted residual (not atomic
  across notes).

Rollup cascade (T17; replaces one-level step 5)
- Worklist = parents of every item whose state changed in the committed
  write set (item, targets). Each: re-read, `EvaluateAdvance`, plan with
  effects, write targets then parent. Fires enqueue further parents.
- Termination: an item changes state at most once per operation after
  the submit (visited set); an advance whose plan would move a visited
  item is skipped and reported (`unfired-rollup` stays on reconcile).
  `RollupOptions.MaxCascade` (default 8, validated) caps writes per op.
- Gates evaluated before effects on the fired transition; planned-state
  gate check (above) after.

Hardcoded side effects reviewed
- Kept (protocol, not process): lease release on submit; `ask`/`answer`
  park; `resolves` activity resolution; review activity + findings
  (stage output); advance rules (need `all` over children; unify later
  if the allowlist grows).
- Retired: none; no process-specific side effect exists in code (F-54
  removed the reset cascade). Fitness test guards it.

F-55 as config: sample kanban declares no effect (`failing-only`).
`all` = the YAML above on both review types; test builds it by adding
the nodes to the sample YAML tree (no duplicate sample).

### Assignment (F-50)

- `WorkItem.Assignee: RoleName?`; `Assign(RoleName?)` → `AssigneeSet`
  change; frontmatter `assignee` (absent = unassigned). Human edits in
  Obsidian are the store's.
- Valid assignee: a role owning a stage of the item's type; never
  `rollup`, `effect`.
- `assign(item, assignee?)`: human-only (session role `human`); agent
  sessions don't list it; called → `role-denied`, zero writes. Invalid
  role → `rejected`, zero writes. One token-checked save; state, lease
  unchanged; null/blank unassigns.
- Reconcile warning `unknown-assignee` (hand-edited invalid role).
  Warning, not blocking, so `assign` can fix it.
- `claim_next(role)`: step 1 (held) unchanged. Step 2: an item assigned
  to another role (or an unknown one) → `not-ready` naming the assignee,
  listed in `no-ready-task`. Step 3: ready candidates across the role's
  stages split into assigned-to-role, then unassigned; existing order
  inside each group.
- Exclusivity stays with the lease (assignment never blocks a
  same-role agent beyond the lease).
- `WorkItemFields.Assignee` (queryable; `JsonLogicTranslator` field).

### Rejected alternatives

- Children embedded in the parent note: siblings share one token, so
  concurrent child claims collide (BA constraint).
- A `children` list on the parent: unbounded list rewrite per create.
  `parent` on the child + backlinks suffice. (The F-45 `next-child`
  counter does write the parent per create; that collision cost is
  accepted to prevent MOVE overwrites.)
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
- F-56 product calls with James: (1) effects may reopen terminal states
  (only via `[effect]` transitions; needed for re-review `all`, since
  `passed` is terminal); alternative: `passed` non-terminal + `States`
  gates. (2) Effect moving a leased target: ignore lease + release it
  (proposed; like rollup) vs reject the submit. (3) Custom frontmatter
  fields: deferred (proposed) vs M2.
- F-51 product calls with James (Review children): review children
  declared at planning vs spawned on entry (Domain); passed reviews not
  rerun after another review's fixes.

### Technical tests (key)

- Definition: every invariant above fails load, all reported at once;
  `"*"` expansion; another type's state → `undeclared-state`; flag type
  missing under one type → fails; `ChildItems` type not allowed → fails;
  advance trigger without a `rollup` transition → fails.
- Definition: `States` selector over a mixed child list fails load; empty
  `Class` resolution fails load; renaming a terminal state keeps class
  gates/derived rules valid.
- Policy: gate `all-in`/`none-in`/`Min` with each offending child named;
  story→done blocked by a `fixed` and by a parked finding; F-33 gate per
  child type (task `obsolete`, finding `wont-fix` both pass); `fixed`
  finding → `needs-revision`;
  uncommitted children ignored by gates; advance fires only with ≥ 1 child
  and all in state; readiness per rule (parent state, ancestor dep, sibling
  dep at `satisfies-siblings`, unflagged terminal dep, foreign live lease);
  reconcile per violation code incl. chain break and cycle; derived rules
  over activities and children; applier: children create/update/reject,
  review outcome/finding mismatch, both feedback modes.
- Ids: reserve 412 with token → no retry; without → retried up to
  `MaxAttempts` then `precondition-failed`; concurrent reserves → disjoint
  blocks; start = max(counter, existing + 1) incl. legacy; gaps on create
  failure never reused; migration marker loser writes nothing.
- Application: submit order = reserve, children, item, parent; item 412 →
  children uncommitted and listed; advance race (two sibling commits) →
  exactly one parent move; sibling claims concurrently both succeed;
  raise_flag writes only the flag note + the item's `next-child`.
- Obsidian: create = POST temp → MOVE no-overwrite; 409 → temp DELETEd +
  `already-exists`; sweep deletes only expired temp notes; temp folder
  excluded from reads/queries; fitness: no `PUT` anywhere, POST/MOVE only
  in `CreateNoteAsync`, DELETE only on `TempFolder` paths; legacy parse per bullet shape (task, flag, link), unparseable → blocking;
  migration fault injected at each step → re-read loses nothing, re-run
  completes; union read with `migration-incomplete`.
- Mcp: role → tools map from the sample; `answer_decision` hidden for
  agents; CLI verb exits 0/2 only.

F-45 — qa to add / amend Test Plan lines
- [T5] amend TP-240: `ChildIds.Start` = max(counter, existing + 1); counter
  below existing → existing wins; `Format`. Amend TP-237: new children are
  `ChildDraft`s; `Materialize` sets id, parent, `Origin`.
- [T18] reserve with token: one PATCH `next-child` (object replace,
  ifMatch = token), block `[start, start+count)` per suffix, new token
  returned; 412 → `precondition-failed`, no retry.
- [T18] reserve without token: 412 ×k (k < MaxAttempts) → re-read each
  time, succeeds; ×MaxAttempts → `precondition-failed` naming parent +
  attempts; delays full-jitter within cap (fake `TimeProvider`, seeded
  `Random`); options validation.
- [T18] start from legacy parent (no counter, embedded F-1…F-35 → 36),
  new parent (→ 1), counter < hand-made child (→ child + 1); legacy note
  gets only `next-child`, stays legacy; no POST/MOVE/DELETE.
- [T9] mapper round-trips notes with `next-child`, `migration`,
  `aw-create-nonce`; item unchanged, no reconcile finding.
- [T12] amend TP-112: item note gets only `next-child` (state, lease
  unchanged); reserve exhausted → no flag note. Amend TP-290: create
  failure after reserve → gap, next flag skips it.
- [T17] amend TP-170: reserve (t0) → creates → item with t1; reserve 412
  → `precondition-failed`, zero creates; create failure after reserve →
  item not saved, next submit's ids skip the gap.
- [T16] amend TP-160/162/163: step 1 live marker → reject, zero writes;
  marker PATCH 412 → zero creates; step 4 ifMatch = t1; failure before
  step 4 → body byte-identical, marker only. Expired marker → proceeds.
  `LeaseDuration` validation.
- [T8] nonce mismatch → `already-exists` (detection only); sweep fault ≠
  cancellation → create still succeeds, error logged; temp DELETE failure
  logged.
- [T18] F-47: amend TP-314 → undecorated reserve on a legacy note →
  `legacy-format`, zero writes; TP-313 legacy case → migrated family
  (F1…F35 notes) → F36. Relabel TP-317 [T16]: `MigratingChildIdAllocator`
  on legacy parent or embedded child → family migrated, counter on the
  target's note; live marker → `precondition-failed`, zero creates;
  with `expected` → migrated, then `precondition-failed`.
- [T16] F-48: renewal PATCH before each step-2 write; renewal 412 → zero
  further POST/MOVE/PATCH; TP-160/163 "t1" → latest chained token.
- [T15] per T15 F-45 bullet. Drop any line expecting reconcile to flag an
  overwritten note (no nonce reconcile check).

F-51 — qa to add / amend Test Plan lines (Review children)
- [T7] amend TP-50: + `code-review`, `security-review`; pairs
  story→each, each→finding; no story review stage; review `pending`
  stage `child-items`, `parent-states: in-review`.
- [T7] amend TP-58: story → `done` rejected per review child not `passed`
  (named); non-terminal finding = `open`, `awaiting-human`; `test-planned`
  with 0 of either review type rejected (`Min`); F-33 incl. review types.
- [T7] amend TP-262: finding dev stage none; review stage Acceptance
  Criteria.
- [T7] add: review `pending → passed|changes-requested` by its own role
  only; `changes-requested → pending` by `rollup` only; advance
  `findings-resolved` per review type; `passed` gated by findings
  terminal; `story-defined.json` without a review type → `schema-invalid`.
- [T12] add: review child not claimable while story ≠ `in-review` (reason
  names parent state); code- and security-review claimed concurrently →
  both leased.
- [T17] add: review with 2 findings; one `fixed` → no fire; both → review
  `pending` (one advance, `rollup`); round-2 findings gate alone.
- [T17] add: one review `findings` → story `needs-revision`, other review
  unaffected; human `done` with a review not `passed` → `rollup-blocked`
  naming it; both `passed` → accepted.
- [T15] amend TP-300: review child with 3 findings → 3 notes under it; one
  `fixed`; rest + activity byte-identical. TP-302: story → `done` with a
  review not `passed` rejected. TP-184: `fixed, verified` → `fixed`.

T5 decisions — qa to add / amend Test Plan lines
- [T5] amend TP-37: via `WorkflowPolicy.CheckReadiness`; wrong state,
  wrong stage, parent state ∉ `ParentStates`, missing parent → `not-ready`.
- [T5] amend TP-41: `PermittedTriggers` takes `ItemContext`; a gated
  transition without `when` whose gate fails isn't listed; passes → listed.
- [T5] amend TP-235: `>1 parent value` = `Parent` + extra `parent`
  relation(s) in the `ItemContext`; `MaxDepth` default 8.
- [T5] add: `ItemContext.Parent` = `Ancestors[0]`, null when empty;
  reconcile warnings include `ctx.StoreReport`.
- [T5] add: review findings shape per mode: `ChildItems` entry with `id`
  → `schema-invalid`; `ActivityRecords` entry missing `title`/`text` →
  `schema-invalid`.
- [T2/T5] amend TP-06: `not-ready` in the new codes.
- [T7] add: YAML type without `initial` → load fails; loaded
  `ItemTypeDefinition.Initial` never null.
- [T9] add: note with 2+ parent values → `Parent` = first, each extra a
  `parent` relation (not dropped); reconcile → `illegal-child` (TP-235).
- [T10] amend TP-89: `MaxDepth` bound from config (default 8), validated.
- [T19] add: one report type; `Versioned<T>.StoreReport` and
  `Reconcile` output share it; TP-08/TP-43 still pass.

F-56 / F-50 — qa to add / amend Test Plan lines
- Retarget TP-361 → [T20] (+ [T22] parse/allowlist), TP-360 → [T17];
  drop "pending architect design"; reset wording → effect (selector
  `siblings`, types, class, `set: {status}`).
- [T20] load fails, all at once: undeclared type; pair not allowed for
  selector; `self` with filters or `status`; field ∉ {status, assignee,
  priority} (`lease`, `owner`, `transitions`, `id`, `type`, `parent`
  each named); literal status without an `effect` transition from each
  selected state; `effect` transition with effects or `when`; terminal
  exit with roles ≠ `[effect]`; stage owned by `effect`; effects on
  `answer`. Valid effect loads.
- [T20] `WorkItem.Assign` → `AssigneeSet`; null unassigns; record with
  `cause`.
- [T21] planner: each selector (incl. self assignee, siblings exclude
  self, no match no-op); type/class filter per target type; literal and
  `if` expressions over `item`/`target`/`output`; bad value (undeclared
  state, non-integer priority, invalid role) → `rejected`, zero commands;
  conflicting sets → `rejected`; target gate miss → `rejected` naming
  target; planned state violating its own/parent gate → rejected; status
  effect writes `effect` record with `op` + `cause`, releases lease.
- [T21] reconcile: `uncommitted-effect` warning; `unknown-assignee`
  warning. Readiness: assigned elsewhere → `not-ready` naming assignee.
- [T22] YAML `effects` round-trip; operator outside allowlist, unparsable
  expression, `var` root unknown, over-depth → load fails with YAML path;
  options allowlist ⊄ supported → options invalid; evaluator: literals,
  var, if, comparisons, and/or; sample loads with zero effects;
  fixture (sample + `all` nodes) loads.
- [T22] fitness: `D`/`A` source names no sample type, state, trigger or
  field value.
- [T23] mapper: `assignee` read (absent → null); record `cause`
  round-trip; `assignee` query translated.
- [T11] `AssigneeSet`, `PrioritySet`, record `cause` → PATCH; no PUT.
- [T17] write order reserve → creates → updates → targets → item; target
  412 → item unsaved, written targets listed; item 412 → targets
  changed, `uncommitted-effect` on reconcile; re-submit no double move;
  rollup path applies effects (sample `all` fixture: second review
  `passed` → `pending`, one `rereview` record, story `done` rejected);
  cascade: grandparent advance fires; revisit skipped; `MaxCascade`.
- [T12] claim: assigned-to-role before unassigned (either stage);
  other-role assigned skipped, reason names assignee; unassigned = old
  behavior; assigned + foreign live lease → not claimable until expiry.
- [T24] `assign` by human: one save, state + lease unchanged; unassign;
  invalid role → `rejected`, zero writes; agent session: not listed,
  called → `role-denied`, zero writes; 412 → `precondition-failed`.

### Lean plan (user, 2026-09-26: usable before cloud credit runs out)

Supersedes the M2/M3 ordering below until done: T18 → T11 → T12 ∥ T17 (no
effects) → T14. One dev pass + one combined code/security review per task;
findings fixed in the same pass. Deferred until after: T20–T24 (F-56
effects, F-50 assignment), T13, T15, further BA/qa spec passes. F-9 live
checks run locally before trusting writes.

### Delivery order (user, 2026-09-26: working system first; gold plating last)

1. **M1 — read-only server works against the vault:** T9 fixes → T7
   (without `MermaidExporter`) → T10 (read MCP tools).
2. **M2 — enforced writes on typed items:** T20 → T21 (Domain; effects,
   assignment) ∥ T18 → T11 (needs F-9 live check, run locally); T22, T23
   after T20; then T12 ∥ T17 ∥ T24.
3. **M3 — usable in the pipeline (typed items):** T13 (file-scope hook),
   T14 (client samples; F-10), T15 (integration tests).
4. **Deferred to end (not required for the intended flow):**
   `MermaidExporter` (T7 sub-part) and its TPs; T19 (report unify, DRY
   only); T16 legacy micro-migration and open legacy questions (F-49).
   Reporting tools `describe_position(item)` (workflow + current state +
   history + next moves/blockers + children) and `workflow_summary(type?)`
   (per-state counts, live/expired leases) — pair with the Mermaid export.
   Until then legacy notes stay read-only (reader already parses them;
   writes/reservations on legacy items return `legacy-format`). Legacy
   mitigations get patched in as real vault needs show up.

### Parallelism

T9 → T19. T2 → T3 → T4 → T5 (one Domain chain: each removes what the next rebuilds,
so every commit builds). T3 → T6. T8 reopen is independent.
{T5, T6} → T7. {T6, T8} → T9. T9 → T11 (F-9). {T9, T10, T11, T18} → T16 (F-47).
{T5, T7, T9} → T10. {T5, T9, T10, T11} → T18 → T12 ∥ T17. T10 → T13.
{T12, T13, T17} → T14 (F-10). {T12, T13, T16, T17} → T15.
T5 → T20 → T21 (Domain chain). T20 → {T22, T23, T11}. {T21, T23} → T12.
{T21, T22, T23} → T17. {T10, T11, T21, T23} → T24. T24 → {T14, T15}.
Parallel groups: {T4, T6}, {T8, Domain chain}, {T13, T18}, {T13, T16},
{T12, T13, T16, T17}.

## Test Plan

- Format: `TP-NN [task] check`. Tests live in the task's `T/...` scope.
  Ids grouped per task; Rev 6 additions use 150+ blocks, F-45 additions
  310+, T19 340+, F-51/F-52/F-54/F-55 350+, F-57 362+, T10 review fixes
  390+ (gaps intended).
- Deferred (lean plan, orchestrator 2026-09-26): F-56/F-50 lines from TD
  "F-56 / F-50 — qa to add / amend" (T20–T24, T11/T12/T17 effect and
  assignee parts) and F-58 not yet written; TP-360 → [T17], TP-361 →
  [T20]/[T22] re-point pending with them.
- UC-n = nth use case above. AC ids = group letter + position: Q query,
  E enforcement, H types/hierarchy, R rollups, C claiming, F review
  feedback, B review children, G flags, D decisions, S file scope,
  V derived, P persistence, X structure.
- Ticks kept only where the line and the implemented behavior stand
  unchanged. Retired (Rev 6 model deleted): TP-14 (→ TP-112), TP-16
  (→ TP-200), TP-24.
- T4 (ec6506c) deleted the embedded-task tests (`AllTasksAt`,
  per-task reconcile/ask/applier cases). No line orphaned: TP-39 (typed
  gates), TP-42 (`children`), TP-43 (per-type), TP-44 (any type) are the
  typed-item equivalents, owned by T5.
- Time: inject `FakeTimeProvider` / `now`; no wall clock, no sleeps.
  `OperationId` via fake `IOperationIdSource`.
- Sample-bound checks iterate the sample's declared states, not a
  hard-coded list, so a sample change can't silently weaken them.

### Traceability — use cases

| UC | Test cases |
|---|---|
| UC-1 query via one abstraction | TP-45, TP-46, TP-48, TP-73, TP-80, TP-279, TP-283 |
| UC-2 claim next, any type | TP-100–TP-102, TP-104, TP-293 |
| UC-3 stage context only | TP-74, TP-81 |
| UC-4 submit → only legal next state | TP-30–TP-32, TP-42, TP-108, TP-109, TP-117, TP-141, TP-170 |
| UC-5 raise_flag / ask_decision always out | TP-44, TP-112, TP-113, TP-119, TP-290, TP-295, TP-311 |
| UC-6 compare-and-swap writes | TP-62, TP-91, TP-107, TP-140, TP-146, TP-160, TP-172, TP-174, TP-310, TP-311 |
| UC-7 status vs activity outcomes | TP-15, TP-36, TP-83, TP-117, TP-118, TP-238, TP-239 |
| UC-8 workflow in config | TP-20–TP-27, TP-50–TP-59, TP-210–TP-222, TP-260, TP-350, TP-355, TP-356, TP-361 |
| UC-9 generic ports | TP-45, TP-47, TP-48, TP-73 |
| UC-10 typed relations canonical | TP-18, TP-19, TP-42, TP-71, TP-72, TP-95, TP-201, TP-287 |
| UC-11 transition timestamps | TP-11, TP-109, TP-178 |
| UC-12 one ready child per agent | TP-37, TP-38, TP-102–TP-107, TP-146, TP-149, TP-232, TP-233, TP-292, TP-293, TP-357 |
| UC-13 human answer_decision | TP-12, TP-34, TP-114, TP-115, TP-144 |
| UC-14 file edits vs claimed item scope | TP-120–TP-134, TP-145 |
| UC-15 types with own lifecycles | TP-50, TP-351, TP-353, TP-210–TP-212, TP-243, TP-246 |
| UC-16 allowed child types | TP-50, TP-352, TP-214, TP-216, TP-235, TP-237 |
| UC-17 gate rollups | TP-39, TP-58, TP-177, TP-223, TP-230, TP-236, TP-245, TP-351, TP-359 |
| UC-18 advance rollups | TP-59, TP-178–TP-180, TP-231, TP-302, TP-351, TP-358 |
| UC-19 findings as child items | TP-175, TP-184, TP-238, TP-248, TP-300, TP-353, TP-358 |
| UC-20 review child per reviewer role | TP-50, TP-58, TP-300, TP-302, TP-351, TP-352, TP-354, TP-356–TP-360 |
| UC-21 feedback mode per review stage | TP-176, TP-216, TP-238, TP-248, TP-301 |
| UC-22 flag as child item | TP-112, TP-183, TP-263, TP-290, TP-291, TP-330 |
| UC-23 parent sections in context | TP-81, TP-89, TP-262 |

### Traceability — acceptance criteria

| AC | Test cases |
|---|---|
| Q1 unsupported field → `NotSupported(field)` | TP-46, TP-49, TP-73, TP-80 |
| Q2 `get_context` = projection only | TP-74, TP-81 |
| Q3 prose id → `references` | TP-71 |
| Q4 typed relation round-trip, frontmatter wikilink | TP-72, TP-95, TP-287 |
| Q5 query by parent → direct children with type | TP-48, TP-283 |
| Q6 parent projection sections only | TP-81, TP-262 |
| E1 `claim_next` stage state, no live lease, token-checked | TP-100, TP-101, TP-104, TP-107 |
| E2 failing submit → every reason (incl. rollup), nothing written | TP-30, TP-42, TP-53, TP-108 |
| E3 valid submit → single next state + record, one write | TP-11, TP-109, TP-117, TP-141 |
| E4 tools listed per role | TP-84, TP-85, TP-87 |
| E5 raise_flag/ask_decision always permitted; ask parks in type's park | TP-44, TP-112, TP-113, TP-119 |
| E6 unreachable persisted state → reconcile | TP-35, TP-43, TP-76, TP-82, TP-92, TP-142, TP-147 |
| E7 undeclared status for the type rejected by definition lookup | TP-21, TP-56, TP-116, TP-243 |
| H1 per-type states/initial/transitions; one park per staged type; foreign state/type fails load | TP-23, TP-210–TP-212 |
| H2 exactly one declared type, else blocking | TP-79, TP-243, TP-273 |
| H3 disallowed parent→child create rejected, nothing written | TP-214, TP-237 |
| H4 ≤ 1 parent, acyclic; persisted break blocking | TP-201, TP-235, TP-247, TP-79, TP-89 |
| H5 child owns state/lease/records; parent + siblings unchanged | TP-110, TP-113, TP-184, TP-186, TP-244 |
| H6 concurrent claims/submits on typed sibling children both succeed | TP-149, TP-186, TP-292, TP-357 |
| H7 legacy siblings concurrent → one migrates + succeeds, other `precondition-failed`, retry succeeds (F-38) | TP-160, TP-307, TP-321 |
| H8 write to legacy embedded child → family migrated first, lands on child's note | TP-99, TP-164, TP-296, TP-304, TP-317 |
| H9 stage creates only declared child types; update only own, initial | TP-237, TP-174 |
| H10 missing parent / disallowed pair on read → blocking | TP-235, TP-79 |
| R1 gate reject names each child id + state | TP-39, TP-177 |
| R2 sample story → done blocked by unfinished task / non-terminal finding / review not `passed` | TP-58, TP-245, TP-302, TP-359, TP-362 |
| R3 direct children only; no rule → never gated | TP-230 |
| R4 advance fires with record in same operation | TP-178, TP-231, TP-302 |
| R5 advance fail → child stands, parent `unfired-rollup` | TP-179, TP-236 |
| R6 persisted gate break → reconcile naming rule + child | TP-236 |
| R7 rule with undeclared type/state/trigger or disallowed pair → load fails | TP-218, TP-219, TP-223 |
| C1 readiness (stage state, lease, parent state, own + ancestor deps) | TP-37, TP-41, TP-38, TP-234, TP-293, TP-357 |
| C2 per-type dependency- and sibling-satisfying lists | TP-213, TP-59 |
| C3 sibling vs non-sibling edge, never both lists | TP-232 |
| C4 S/T1/T2/T3 example | TP-233, TP-293 |
| C5 exactly one item, ordering, one write | TP-100, TP-102 |
| C6 claim result fields | TP-103 |
| C7 re-claim returns same item | TP-104, TP-148 |
| C8 concurrent claim → one winner | TP-107, TP-146 |
| C9 foreign expired stealable; own expired still held | TP-33, TP-38, TP-104, TP-105 |
| C10 `no-ready-task` with reasons, nothing written | TP-106, TP-294 |
| C11 accepted submit releases claim, same write | TP-109, TP-110 |
| C12 live claim = claimed item for scope | TP-123, TP-127 |
| C13 sample task `in-review → done` via own review stage | TP-59 |
| F1 feedback mode declared, default `child-items`, bad finding type fails load | TP-216 |
| F2 `findings`/`clean` mismatch → `schema-invalid` | TP-238, TP-248 |
| F3 `child-items`: N finding children under the item the stage acts on + activity, one operation | TP-175, TP-238, TP-300, TP-358 |
| F4 one finding moves, siblings + activity unchanged | TP-184, TP-300 |
| F5 `activity-records`: records, no children, unresolved until resolving stage | TP-176, TP-239, TP-301 |
| B1 planning omits a review type → `test-planned` rejected naming it, nothing written | TP-58, TP-352 |
| B2 review child ready only while story `in-review`; own reviewer role; independent claims/submits | TP-351, TP-357 |
| B3 `clean` → `passed`; `findings` → `changes-requested` + finding children, story `in-review` + `needs-revision` | TP-351, TP-354, TP-359 |
| B4 last finding terminal → review `pending` by `rollup`, record | TP-351, TP-358 |
| B5 no reset effect → only the reopened review returns to `pending`; passed stay `passed` | TP-356, TP-359 |
| B6 reset effect on trigger X: children of T in class C → S, same save, records; parent gate rejects until passed | TP-360 |
| B7 reset effect with undeclared type/trigger/class or foreign target state → load fails | TP-361 |
| B8 submit toward `passed` with a non-terminal finding → rejected naming it | TP-351, TP-358 |
| G1 `raise_flag` → flag child in initial state; item unchanged | TP-112, TP-290 |
| G2 flag type allowed under every type, else load fails | TP-214, TP-263 |
| G3 flag moves only by its type's transitions/roles | TP-183, TP-246 |
| D1 answer written, pre-ask state, one write | TP-12, TP-34, TP-114, TP-144 |
| D2 `answer_decision` hidden + `role-denied` for agents | TP-84, TP-115, TP-143 |
| D3 not parked → rejected, nothing written | TP-13, TP-115 |
| D4 ask on child parks only the child | TP-113, TP-306 |
| S1 scope = repo-relative globs on file-scoped types | TP-04, TP-203 |
| S2 in-scope path allowed | TP-120, TP-126, TP-134 |
| S3 out-of-scope blocked, reason names path + scope | TP-120, TP-126, TP-145 |
| S4 escaping path blocked before glob | TP-121, TP-125, TP-128, TP-131–TP-134 |
| S5 no scope / unscoped type / no claim → `no-file-scope` | TP-123, TP-126, TP-127, TP-145 |
| S6 server unreachable/error → hook blocks | TP-126, TP-129, TP-130 |
| V1 derived `reviewed`/`needs-revision` (both modes), not persisted/settable | TP-17, TP-36, TP-83, TP-117, TP-118, TP-245, TP-354 |
| V2 derived rules per type over activities and children | TP-220, TP-242 |
| P1 edit = token-checked partial update, never whole note | TP-61, TP-90, TP-91, TP-94 |
| P2 create where note exists at MOVE check → `already-exists`, note unchanged | TP-98, TP-268, TP-305, TP-333 |
| P3 stale migrator: marker renewal fails → zero further writes | TP-322, TP-333 |
| P4 foreign create in MOVE window → detection-only residual (pending F-9) | TP-325 |
| P5 delete only server-created temp notes | TP-268, TP-270, TP-272, TP-327 |
| P6 fitness: no PUT; PATCH body; POST/MOVE only in create; DELETE only temp | TP-60, TP-61, TP-266, TP-267, TP-272 |
| P7 stale caller token → `PreconditionFailed`, nothing written, one attempt | TP-62, TP-91, TP-140, TP-160, TP-170, TP-310 |
| P8 no parent token → counter PATCH only re-read + retried, bounded, jittered | TP-112, TP-311, TP-314, TP-330 |
| P9 legacy parent/child → family migrated under marker, then reserve; live marker/412 = stale counter token | TP-313, TP-317, TP-321 |
| P10 counter retry exhausted → `PreconditionFailed`, no child | TP-112, TP-311 |
| P11 no other automatic retry | TP-62, TP-91, TP-107, TP-310, NFR no auto-retry |
| X1 five projects in `.slnx` | TP-66 |
| X2 layer rules fitness | existing `LayerDependencyTests`, TP-67 |
| X3 read-only tools ship first | TP-87 |
| X4 sample declares story, task, finding, flag, one review type per reviewer role, pairs, a review stage per mode | TP-50 |

Decisions without an AC

| Decision | Test cases |
|---|---|
| F-32 legacy read | TP-273–TP-281, TP-291 |
| F-38 legacy children read-only; first write migrates family | TP-296, TP-307 |
| F-32 micro-migration (partial failure, idempotent re-run) | TP-99, TP-160–TP-169, TP-304 |
| F-35 create-if-absent (POST temp + MOVE, 409, temp cleanup, fitness) | TP-98, TP-173, TP-267–TP-272, TP-305 |
| F-24/F-26/F-28 transport reopen | TP-68, TP-69, TP-265, TP-266 |
| F-40 half-migrated link bullets | TP-166, TP-281 |
| F-41/F-44 `TempFolder` rules, default | TP-78, TP-271 |
| F-43 create nonce (detection only) | TP-282, TP-325 |
| F-45 child id allocation, migration marker, T8 carry-overs | TP-112, TP-170, TP-237, TP-240, TP-290, TP-310–TP-317, TP-320, TP-321, TP-326, TP-330–TP-332 |
| F-47 legacy target: migrate family, then reserve (T16 decorator) | TP-313, TP-314, TP-317 |
| F-48 stale migrator stopped by marker renewal | TP-163, TP-322, TP-333 |
| T8 sweep cap, permanent temp DELETE | TP-327 |
| T5 decisions (`CheckReadiness`, gated `PermittedTriggers`, multi-parent contract, finding shapes) | TP-06, TP-37, TP-41, TP-51, TP-79, TP-89, TP-235, TP-247, TP-248 |
| T19 one report type | TP-340 |
| F-51 review children (types, pairs, planning-declared, reopen via advance) | TP-50, TP-58, TP-184, TP-262, TP-300, TP-302, TP-351–TP-354, TP-357–TP-359 |
| F-52 obsolete/cancelled carry no output-schema guard, any role | TP-355 |
| F-54 architect declares reviews; only the failing review reopens | TP-352, TP-356, TP-359 |
| F-55 reset effect (superseded by F-56; lines deferred) | TP-356, TP-360, TP-361 |
| F-57 abandoned reviews don't block `done`; ≥ 1 passed per type | TP-362 |
| T10 review fixes (install-folder settings, `store-unavailable`, actor charset, startup order) | TP-390–TP-393 |
| Sample status ownership per `.agents/pipeline.md` | TP-350 |
| F-27 review notes | TP-09, TP-78, TP-182, TP-260, TP-290, TP-295 |

### Test cases

T2 — primitives
- [x] TP-01 [T2] `Outcome` combine keeps every violation in order; any `Failed` → `Failed`; `Failed` with zero violations not constructible.
- [x] TP-02 [T2] Id/name value objects reject null, empty, whitespace; equality ordinal, case-sensitive.
- [x] TP-03 [T2] `Lease` live iff `now < expires`: `now == expires` expired, `expires − 1 tick` live.
- [x] TP-04 [T2] `FileScope` accepts repo-relative globs; rejects empty glob, rooted (`/x`, `C:\x`), and `..`-containing globs; empty list allowed (policy fails closed).
- [x] TP-05 [T2] `ActivityKind`/`ActivityOutcome`/`RelationKind`/`ViolationCode`: well-known strings round-trip; unknown → `Custom`, no throw.
- [x] TP-06 [T2/T5] New codes (`undeclared-type`, `not-ready`, `illegal-child`, `hierarchy-cycle`, `rollup-blocked`, `unfired-rollup`, `uncommitted-child`, `legacy-format`, `legacy-unparseable`, `migration-incomplete`, `malformed-note`, `already-exists`) round-trip and are in `WellKnown`; `ItemTypeName`, `OperationId` follow TP-02.
- [x] TP-07 [T2] `ValueList<T>` (Primitives): order-sensitive equality + matching hash; `FileScope` and `Outcome` equality give the same results as before the move.
- [x] TP-08 [T2] `Versioned<T>` carries value, token, `StoreReport` (default empty, never null); `ReconcileReport` behaves as before its move.
- [x] TP-09 [T2] `Outcome.Combine` with a null element → `ArgumentNullException`; `NonBlankString` ctor `private protected` (reflection); every kind VO answers `IsCustom` identically for the same value.

T3 — `WorkItem`
- [x] TP-10 [T3] Each command records exactly its expected `WorkItemChange`s; only `Created` carries the whole note.
- [x] TP-11 [T3] `ApplyTransition(.., op?)` sets state + appends `{from,to,role,actor,at=now,op}` in one `PendingChanges`; `op` null when not given.
- [x] TP-12 [T3] `AnswerDecision` fills answer/by/at on the last unanswered decision only; earlier decisions unchanged.
- [x] TP-13 [T3] `AnswerDecision` with no pending decision → `Failed`, zero changes.
- [x] TP-15 [T3] `Activity` append-only; `ResolveActivity` on unknown/already-resolved → `Failed`.
- [x] TP-17 [T3] No command/setter for derived states; `PendingChanges` never holds one.
- [x] TP-18 [T3] `SetRelations(kind)` replaces only that kind; `references` not settable.
- [x] TP-19 [T3] `SetRelations(parent|child)` → `Failed`, zero changes.
- [x] TP-200 [T3] `Claim` sets lease `(actor, expires)` → one change; `Release` clears it → one change; `Release` with no lease → `Failed`, zero changes.
- [x] TP-201 [T3] `Type` and `Parent` have no setter or command (reflection); set only by `Create`.
- [x] TP-202 [T3] `WorkItem.Create(..)` → exactly one `Created` change holding type, parent, initial state, origin, scope, relations, sections; zero transition records.
- [x] TP-203 [T3] `SetScope` replaces scope, one change; `Retitle` blank → `Failed`.
- [x] TP-204 [T3] `Activity.Findings`: `FindingRecord` blank title/text rejected; order kept; activity without findings has an empty list.

T4 — `WorkflowDefinition` (type registry)
- [x] TP-20 [T4] `Create` returns every invariant violation at once, not the first.
- [x] TP-21 [T4] Transition/stage/rule referencing an undeclared state (e.g. `reviewed`) → `undeclared-state`.
- [x] TP-22 [T4] Same (from, trigger, role) without distinguishing `when` → load fails.
- [x] TP-23 [T4] Park: 0 or 2 park states; exit not `answer`; target not `ReturnToOrigin`; agent role on `answer` → each fails.
- [x] TP-25 [T4] Boundaries per type: duplicate state names fail; empty states fail; `initial` undeclared fails (missing `initial` → TP-51, T7 config DTO); minimal valid (one staged type with park + flag type, `*`→flag) loads.
- [x] TP-26 [T4] Derived rule on undeclared state/activity → load fails.
- [x] TP-27 [T4] Declared `ask` transition → load fails; `Create` synthesizes exactly one `ask` per stage state → park, role = that stage's role; none from park, terminal or non-stage states.
- [x] TP-28 [T4] Output map `relations` listing `references`, `parent` or `child` → load fails.
- [x] TP-210 [T4] Zero types or duplicate type names → fail; `TypeOf(undeclared)` → `undeclared-type`.
- [x] TP-211 [T4] Transition/stage/derived reference to another type's state → `undeclared-state`, message names the type.
- [x] TP-212 [T4] Staged type with 0 or 2 parks fails; unstaged type with 0 parks loads; each type's synthesized `ask` targets its own park.
- [x] TP-213 [T4] `satisfies-dependencies` on a non-terminal state fails; none in the definition fails; `satisfies-siblings` on a park fails, on any other state loads.
- [x] TP-214 [T4] Child rule naming an undeclared type fails; `"*"` expands to every type (flag under flag, finding, task, story); flag type not allowed under one type → fails; `flag-type`/`finding-type` undeclared → fails.
- [x] TP-215 [T4] Child-capable type without `id-suffix`, suffix not ASCII letters only, or duplicate suffix (case-insensitive) → fails; top-level-only type without suffix loads.
- [x] TP-334 [T4] Derived rule with empty conditions → fails load.
- [x] TP-216 [T4] `review:` without `feedback` → `ChildItems(def.FindingType)`, kind `review-pass`; `ChildItems(t)` or `Output.Children` type not allowed under the stage's type → fails.
- [x] TP-217 [T4] `ParentStates` not a state of an allowed parent type → fails; `ParentProjection` kept in order.
- [x] TP-218 [T4] Gate: undeclared type, disallowed pair, `Min < 0` → each fails; quantifier only `all-in`/`any-in`/`none-in`.
- [x] TP-219 [T4] Advance: undeclared type/state/trigger; trigger without a parent-type transition whose roles include `rollup` → fails; stage role `rollup` → fails; reserved `ask`/`answer` as trigger → fails.
- [x] TP-220 [T4] Derived `Children(type, q, states)` with undeclared/disallowed type or foreign state → fails; rules sharing a name load (OR'd).
- [x] TP-221 [T4] Deleted model absent (reflection over Domain): `TaskStates`, `TaskSettings`, `WorkUnit`, `PipelineTask`, `Flag`, `TaskDependency`, `TaskId`, `TransitionRecord.Task`, `Activity.Task`; no `"task"`/`"finding"`/`"flag"` type literal in `src/AgentWorkflow.Domain` sources.
- [x] TP-222 [T4] Each load invariant violated alone → exactly its code; all violated together → all reported.
- [x] TP-223 [T4] `StateSelector`: `States` over a mixed child list, or naming another type's state → fails; `Class` resolving empty for any listed child type → fails naming type + class; `Resolve` per class (`terminal`, `non-terminal` incl. park, `park`, `satisfies-dependencies`, `satisfies-siblings`); renaming a terminal state keeps class gates/derived rules valid.
- [ ] TP-361 [T4] F-55 (pending architect design): reset effect naming an undeclared trigger, type or state class, or a target state not declared by that type → load fails, each reported; valid effect loads.
- [x] TP-224 [T4] Stageless type: no park required, no synthesized `ask`, not claimable; derived rule `State` optional, when set must be the item type's.

T5 — policy
- [x] TP-30 [T5] `Evaluate` with wrong role + foreign live lease + 2 failing guards + gate miss → all 5 violations.
- [x] TP-31 [T5] `when` picks clean vs findings target; both match → `ambiguous-transition`; none → `illegal-transition`.
- [x] TP-32 [T5] Trigger not declared from current state of the item's type → `illegal-transition`.
- [x] TP-33 [T5] Lease check: foreign live → `lease-held`; own expired → pass; no lease / foreign expired → `lease-held`.
- [x] TP-34 [T5] `ReturnToOrigin` = `from` of the transition into the type's own park; from a story stage and from a task stage.
- [x] TP-35 [T5] `Reconcile`: state not in its type; last `to` ≠ state; illegal `from → to`; chain break `records[i].From ≠ records[i-1].To`; clean → empty; returns only, records no change.
- [x] TP-36 [T5] `Derive` (sample-shaped): in-review + latest review-pass clean + no non-terminal finding child → `reviewed`; finding `open`, `fixed` or parked, or latest review-pass `findings` unresolved → `needs-revision`; all findings `verified`/`wont-fix` and activity resolved → neither; other state → no `reviewed`; older activity of the kind ignored.
- [x] TP-37 [T5] `WorkflowPolicy.CheckReadiness` one case per rule: wrong state, wrong stage, parent state ∉ `ParentStates`, missing parent → `not-ready`; foreign live lease; own dep unmet; missing dep id; unflagged terminal dep (`obsolete`) → `dependency-unmet` naming the state; blocking reconcile on the item; all failures returned with dep id + state, parent state, or lease holder.
- [x] TP-38 [T5] Foreign expired lease → ready; own expired lease → ready for self.
- [x] TP-39 [T5] Gates `all-in`/`any-in`/`none-in`: pass; one and several offenders → one `rollup-blocked` each (target = child id, message = child state + rule); `Min: 1` with 0 children → one `rollup-blocked` naming `Min`; `Min: 0` with 0 children passes.
- [x] TP-40 [T5] `SectionsPresent`/`FieldsPresent`: missing, empty, whitespace-only → fail.
- [x] TP-41 [T5] `PermittedTriggers(ItemContext)` = triggers `Evaluate` would accept (sans output) from the item's own type, gates applied (target never depends on output): gated transition without `when` whose gate fails → not listed, passes → listed; `ask` only for the lease holder in a stage state; no `answer` for agents; no `rollup`-only trigger for agents.
- [x] TP-42 [T5] `OutputApplier`: `sections` → `ReplaceSection`; `activities` → `AppendActivity`; `relations` → `SetRelations` for that kind only; `children` → `SubmitPlan.NewChildren`/`UpdatedChildren`. Undeclared part or disallowed kind → `schema-invalid`; all violations accumulated; zero effects on failure.
- [x] TP-43 [T5] `Reconcile` severity: blocking list holds `undeclared-type`, `undeclared-state`, `unreachable-state`, `illegal-child`, `hierarchy-cycle`, `rollup-blocked`, `uncommitted-child`, park/decision mismatch both ways; warnings hold `untracked-history`, `malformed-lease`, `unfired-rollup`, store warnings from `StoreReport`. Empty history at `initial` → clean; elsewhere → `untracked-history` only.
- [x] TP-44 [T5] `Evaluate(ask)` on any type: needs own lease on that item; own expired unstolen passes; none/foreign → `lease-held`; parked or terminal → `illegal-transition`.
- [x] TP-230 [T5] Gates count direct committed children only: blocking grandchild ignored; uncommitted child (origin op on no parent record) ignored; type with no rule never gated.
- [x] TP-231 [T5] `EvaluateAdvance`: fires only with ≥ 1 child of the type and all in `States`; 0 children, one outside, or parent in a state the trigger doesn't leave → null; foreign live parent lease ignored; parent gate/guard miss → null.
- [x] TP-232 [T5] F-34 matrix: same-parent dep at a sibling-only state (`in-review`) → met; different-parent dep at it → unmet naming dep + `in-review`; both at `done` → met; both top-level (no parent) → non-sibling rule; sibling dep at a state that only satisfies dependencies (custom def) → unmet.
- [x] TP-233 [T5] AC C4 example: S, S2 `in-progress`; T1, T2 under S; T3 under S2; T2, T3 `depends-on` T1. T1 `in-review` → T2 ready, T3 not (names T1 + `in-review`); T1 `done` → both ready.
- [x] TP-234 [T5] Ancestor deps: parent's and grandparent's unmet `depends-on` each block the child, naming the dep.
- [x] TP-235 [T5] Reconcile hierarchy: parent missing, pair not allowed, > 1 parent value (`Parent` + extra `parent` relation(s) in the `ItemContext`) → `illegal-child`; self-parent, ancestor revisit, depth > `MaxDepth` → `hierarchy-cycle`; depth == `MaxDepth` → clean.
- [x] TP-236 [T5] Reconcile rollups: persisted parent state breaking a gate → `rollup-blocked` naming rule + child; advance condition holding while parent is in a trigger-leaving state → `unfired-rollup` naming the rule; child with uncommitted origin → `uncommitted-child` on the child.
- [x] TP-237 [T5] Applier children: no/unknown id → `ChildDraft` (no id; type, initial state, given scope/deps/sections); `Materialize(id)` sets id, parent = item, `Origin(op, stage)`; known id with this stage's origin in initial state → update; other stage's child or past initial → `rejected`; type not in `Output.Children` → `schema-invalid`.
- [x] TP-238 [T5] Review output: `findings` with 0 findings or `clean` with ≥ 1 → `schema-invalid`; `ChildItems` → review activity + N finding children in the finding type's initial state; `ActivityRecords` → activity with N `FindingRecord`s, 0 children.
- [x] TP-239 [T5] Stage with `resolves: [kind]` resolves the item's unresolved activity of that kind; other kinds untouched; `activity-records` findings keep `needs-revision` until then.
- [x] TP-240 [T5] `ChildIds.Start` = max(counter, max existing n + 1), existing = committed, uncommitted and legacy; counter below existing → existing wins; counter above (gap) → counter, gap never reused; no counter, no children → 1; other suffixes ignored; `-T10` counted numerically after `-T9`. `Format` → `<parent>-<suffix><n>`.
- [x] TP-241 [T5] Every wire key is an `OutputKeys` const; unknown top-level output key → `schema-invalid`.
- [x] TP-242 [T5] Derived `Children` condition with `all-in`/`any-in`/`none-in` over 0, 1, many children; same-name rules OR'd.
- [x] TP-243 [T5] Undeclared item type → every policy entry point returns `undeclared-type`; a state valid only for another type (task-only status on a story) → `undeclared-state`.
- [x] TP-244 [T5] A child's `SubmitPlan` never contains its parent or siblings; child `Evaluate` ignores the parent's lease.
- [x] TP-245 [T5] Selectors resolve per child type: story → `done` blocked by a `fixed` and by a parked finding (each named); F-33 gate passes with task `obsolete` + finding `wont-fix`, blocked by task `in-review`; advance `{class: satisfies-dependencies}` fires only when all tasks `done`.
- [x] TP-246 [T5] Stageless type (flag): `Evaluate` checks role only, no lease; wrong role → `role-denied`; never a `Readiness` candidate.
- [x] TP-247 [T5] `ItemContext.Parent` = `Ancestors[0]`, null when empty; reconcile warnings include `ctx.StoreReport`; `HierarchyOptions.Default.MaxDepth` = 8, `MaxDepth` < 1 rejected.
- [x] TP-248 [T5] Review finding shape per mode: `ChildItems` entry with `id` → `schema-invalid`; `ActivityRecords` entry missing `title` or `text` → `schema-invalid` (target `findings[i].<key>`).

T6 — ports
- [x] TP-45 [T6] `IsSatisfiedBy` per node, nested And/Or/Not; empty And = true, empty Or = false.
- [x] TP-46 [T6] `ProviderCapabilities.Check` returns one `not-supported` per unsupported target, prefixed `field:`/`section:`/`relation:` (e.g. `field:owner`), recursing into Not/Or; a section or relation named like a field doesn't share its capability.
- [x] TP-47 [T6] Multi-hop `RelationTo` / aggregation → `not-supported`.
- [x] TP-48 [T6] `FieldEquals(Type, x)` and `ChildOf(id)` (= `FieldEquals(Parent, id)`) evaluate in memory; `ChildOf` matches direct children only.
- [x] TP-49 [T6] `RelationTo(parent|child)` → `not-supported`, target `relation:parent`/`relation:child`.

T7 — definition adapter
- [ ] TP-50 [T7] Sample loads: story, task, finding, flag, `code-review` (`CR`), `security-review` (`SR`); pairs story→task, story→finding, story→each review type, each review type→finding, task→finding, *→flag; no story `in-review` stage (`review-passed`/`changes-requested` removed); review `pending` stage: role = its reviewer, `child-items`, `parent-states: in-review`, output schema `review-pending.json`; task review `activity-records`; per-type park with `human` `answer`; no declared `ask`, synthesized asks present per stage.
- [x] TP-51 [T7] Schema rejects unknown key, missing required key (incl. a type without `initial`; Domain `Initial` is non-null), wrong type; error carries YAML path.
- [x] TP-52 [T7] Unknown guard name or unresolvable/uncompilable `SchemaRef` → load fails (fail fast).
- [x] TP-53 [T7] `OutputSchemaGuard`: invalid output → `schema-invalid` with every schema error; valid → pass.
- [ ] TP-54 [T7] Mermaid: one state diagram per type + one type-hierarchy graph; byte-stable across runs (snapshot).
- [x] TP-55 [T7] Missing/empty/unreadable definition file → fault; never a partial definition.
- [x] TP-56 [T7] YAML with `reviewed`, or a task-only state on story, as a target → rejected by definition lookup.
- [x] TP-57 [T7] Scalar-or-list fields (`child`, `to`, `states`, `all-in`/`any-in`/`none-in`, `parent-states`) → scalar and one-element list load identically; `{class: x}` form parses to `Class`; unknown class → load fails with YAML path.
- [ ] TP-58 [T7] Sample gates: story → `done` rejected for every task state ≠ `done`, every non-terminal finding state (`open`, `awaiting-human`) and every review child state ≠ `passed` (per review type), each child named; story → `obsolete`/`cancelled` rejected with any non-terminal task, finding or review child (F-33); story → `test-planned` with 0 tasks or 0 of either review type rejected (`Min`, names the type).
- [x] TP-59 [T7] Sample task: dev stage at `backlog`, `parent-states: in-progress`; `in-review` satisfies siblings only; `done` satisfies both; `in-review → done` via code-reviewer stage; `tasks-complete` advance targets a story transition with role `rollup`.
- [x] TP-260 [T7] `StateKind`/`Quantifier`/`FeedbackMode` parse: known → value; unknown → load fails with YAML path (F-27).
- [x] TP-261 [T7] Sample mutated one invariant at a time (flag not under one type; `ChildItems` type disallowed; advance trigger without `rollup` transition; gate on disallowed pair) → each fails load; all mutations together → all reported.
- [ ] TP-262 [T7] Sample `parent-projection`: task dev stage = Technical Direction, Test Plan; review `pending` stage = Acceptance Criteria; finding dev stage none (parent = review); others none.
- [x] TP-263 [T7] Sample: flag type is an allowed child of every sample type (incl. flag); flag is stageless (no park), `open → resolved|superseded` by `human` only.
- [x] TP-350 [T7] Sample follows `.agents/pipeline.md`: story `started` by dev only, `approved` (→ `done`) by `human` only; every non-`rollup` role may `obsoleted` from every normal story and task state.
- [ ] TP-351 [T7] Per review type: `pending → passed` (`approved`, `clean`) and `pending → changes-requested` (`findings`) by its own reviewer role only (other reviewer, dev → `role-denied`); `changes-requested → pending` (`findings-resolved`) by `rollup` only; advance `{child: finding, states: {class: terminal}, trigger: findings-resolved}` per review type; `passed` gated by findings all terminal (`open` finding named); `[pending, changes-requested] → obsolete` by reviewers, architect, `human`.
- [ ] TP-352 [T7] Architect `defined` output `children: [task, code-review, security-review]`; `story-defined.json` output missing any review type → `schema-invalid`; `test-planned` gate per review type `all-in: pending, min: 1`.
- [ ] TP-353 [T7] Finding: `open → fixed` (terminal, satisfies both) by dev; `open → wont-fix` (terminal) by `human`; no `verified` state, no `fixed` stage.
- [ ] TP-354 [T7] Story derived: `reviewed` = `in-review` ∧ each review type all `{class: satisfies-dependencies}`; `needs-revision` per review type any-in `changes-requested`; direct story finding rules kept.
- [ ] TP-355 [T7] F-52: transitions targeting a terminal, non-dependency-satisfying state (`obsolete`, `cancelled`) carry no output-schema guard for any role, incl. the stage role; stage role obsoletes from its own stage with empty output → accepted (story `backlog` by business-analyst, task `backlog` by dev, review `pending` by its reviewer); transitions to `done`/other targets still guarded.
- [ ] TP-356 [T7] F-54/F-55 no reset: sample declares no reset effect; `passed` has no outgoing transition and no advance/gate moves it.
- [ ] TP-362 [T7] F-57: story → `done` ignores `obsolete`/`cancelled` review children but still needs ≥ 1 `passed` per review type: one code-review obsolete + one passed + security passed → accepted; every code-review abandoned → rejected naming the type; a `pending`/`changes-requested` review still blocks (TP-58).

T8 — transport (+ `T/Architecture`)
- [x] TP-60 [T8] Fitness: no `PUT` against `/vault/` anywhere in `src/AgentWorkflow.Infrastructure`.
- [x] TP-61 [T8] PATCH JSON body has `targetType`/`target`/`operation` + `ifMatch` (no `If-Match` header); `Markdown-Patch-Version` never `1`.
- [x] TP-62 [T8] 412 → `precondition-failed`; handler invoked once (no retry).
- [x] TP-63 [T8] Heading target → markdown body; frontmatter target → JSON body.
- [x] TP-64 [T8] Token taken from document-map `version`.
- [x] TP-65 [T8] 5xx/timeout → exception (fault), not `Outcome`; item id with `..`, `/`, `\` or rooted → rejected before any HTTP call; spaces/unicode URL-encoded.
- [x] TP-66 [T8] `AgentWorkflow.slnx` lists exactly the five projects.
- [x] TP-67 [T8] Mcp references Infrastructure types only in the composition root (not enforced by `LayerDependencyTests` today).
- [x] TP-68 [T8] `GetNoteAsync` GETs `Accept: text/markdown` with bearer auth, returns the markdown; 404 → `not-found` (target = id) (F-24).
- [x] TP-69 [T8] `ObsidianOptions` validation: base address absolute; `NotesFolder` rejects `.`/`..` segments, control chars, trailing-dot/space segments; timeout > 0 and finite; thumbprint SHA-256 hex; every failure reported; invalid options fail at startup.
- [x] TP-265 [T8] Pin set → only the pinned SHA-256 leaf accepted (CA-trusted other cert rejected; name mismatch on the pinned leaf accepted; SHA-1 doesn't pin; case-insensitive); pin unset → normal validation; pin change applies next handshake (F-28).
- [x] TP-266 [T8] Fitness: no source disables cert validation; validation callbacks only in `PinnedCertificateHandlerFactory`.
- [x] TP-267 [T8] `CreateNoteAsync(id, md)`: POST `/vault/<TempFolder>/<utc-ticks>-<guid>.md` with the note, then MOVE to `<NotesFolder>/<id>.md` via `Destination`, overwrite false; id validated before any HTTP call.
- [x] TP-268 [T8] MOVE 409 → temp DELETEd, `already-exists`, destination untouched; other MOVE failure → best-effort temp DELETE, then fault; failing DELETE doesn't mask the original result; POST failure → fault, no MOVE.
- [x] TP-269 [T8] Two creates in the same tick → distinct temp names.
- [x] TP-270 [T8] `TempNoteSweeper`: runs before the first create per process, then ≤ once per `TempSweepInterval`; DELETEs only `TempFolder` entries whose name ticks are older than `TempNoteMaxAge` (exactly max age kept); unparseable names never deleted; 404 ignored.
- [x] TP-271 [T8] `TempFolder` default `_agentworkflow/tmp`; = `NotesFolder` or containing it → invalid; subfolder of `NotesFolder` valid, incl. default under root `""` (F-41); same path rules as TP-69; `TempNoteMaxAge` > 2 × `Timeout` (POST and MOVE each up to `Timeout`), `TempSweepInterval` > 0.
- [x] TP-272 [T8] Fitness: POST and MOVE only inside `CreateNoteAsync`; DELETE only on `TempFolder` paths; detector self-tests catch and ignore samples (as TP-60). POST also allowed in `SearchAsync` (`/search/`, not a vault path).
- [x] TP-325 [T8] Temp note frontmatter carries `aw-create-nonce`, distinct per create; after MOVE the final note is re-read: nonce match → success; mismatch → `already-exists` (detection only, F-43/F-45).
- [x] TP-326 [T8] Sweep fault other than cancellation → create still POSTs + MOVEs and succeeds, error logged; caller cancellation propagates; temp DELETE failure (409 or other MOVE failure path) logged, original result returned.
- [x] TP-327 [T8] `TempSweepMaxDeletes` default 10, ≤ 0 → invalid (reported with others); one sweep DELETEs ≤ max (failed deletes count); every temp DELETE (409 cleanup, other MOVE failure, sweep) sends `?permanent=true`; DELETE 404 ignored.

T9 — reader
- [x] TP-70 [T9] Typed note → `WorkItem`: `type`, `parent` wikilink, status, title, lease, priority, scope, origin, relations per kind, activities (+ findings), transitions (+ `op`), decisions, sections by heading.
- [x] TP-71 [T9] Prose id → `references`; deduped; self-id excluded; ids already typed not duplicated; ids in code fences pinned (excluded).
- [x] TP-72 [T9] `"[[id]]"` per kind and `parent` → canonical kind; `[[id|alias]]`, `[[id#h]]` → same id; bare id string → reconcile violation, not silent.
- [x] TP-73 [T9] `JsonLogicTranslator` per supported node incl. `type`, `parent` (`==`/`in`); unsupported → `not-supported`, zero HTTP calls.
- [x] TP-74 [T9] `GetSectionsAsync` returns only requested headings (with subheadings); missing heading → absent, not error.
- [x] TP-75 [T9] Malformed frontmatter (see fuzz) → `Failed`/reconcile, never unhandled exception.
- [x] TP-76 [T9] `lease` missing owner, missing expiry, or bad timestamp → no lease + `malformed-lease` warning; well-formed lease read as-is (hand edits undetectable, pinned).
- [x] TP-77 [T9] `child` relation derived from children's `parent`, never read from the note; `priority` missing or non-integer → null, no violation.
- [x] TP-78 [T9] Version GET before note GET; `SearchHit.Filename` re-validated by the id guard (`../x`, `a/b` dropped); hits not directly in `NotesFolder` incl. `TempFolder` (also under root `""`) dropped from query and get.
- [x] TP-79 [T9] Unknown `type` value read verbatim (policy flags `undeclared-type`); `parent` as list/object/number → surfaced for `illegal-child`; 2+ parent values → `Parent` = first, each extra a `parent` relation (not dropped), reconcile `illegal-child` (TP-235).
- [x] TP-273 [T9] Legacy = no `type`: type from first matching `TypeByIdPattern`; no match → `undeclared-type` blocking; parent carries `legacy-format` warning.
- [x] TP-274 [T9] `## Tasks` bullets → `TaskType` children with parent, title, status, `depends-on`, scope; whole bullet kept as `## Description`; `untracked-history`. Golden: this note at 3a61955 → T0–T17 (18 children).
- [x] TP-275 [T9] `## Flags` bullets (with/without `task`, multi-line) → flag children `<parent>-F<N>`. Golden: every flag id in this note at 3a61955 (F-1…F-35, F-4 absent).
- [x] TP-276 [T9] Unparseable bullet → blocking `legacy-unparseable` on the parent naming the bullet; other bullets still parsed; read succeeds.
- [x] TP-277 [T9] Embedded children carry the parent's token; `get` by an embedded child id returns it.
- [x] TP-278 [T9] Legacy children = embedded ∪ notes with `parent` = it; same id in both → embedded wins + `migration-incomplete`.
- [x] TP-279 [T9] Query = hits ∪ embedded children of legacy notes, filtered by `IsSatisfiedBy`; each match once; unsupported predicate → `not-supported` before any HTTP.
- [x] TP-280 [T9] Legacy status not declared for the child type → read verbatim, reconcile `undeclared-state` (never dropped or mapped).
- [x] TP-281 [T9] Half-migrated note (link-list `## Tasks`/`## Flags`, no `type`): `- [[id]]` bullets → children come from notes, not `legacy-unparseable`; link to missing note or note with other `parent` → `legacy-unparseable`; mixed shapes in one section parse (F-40).
- [x] TP-282 [T9] Notes with `next-child`, `migration`, `aw-create-nonce` (typed and legacy) → item equal to the same note without them; no reconcile finding (F-45).

T10 — read path
- [x] TP-80 [T10] `query_work_items` with unsupported field → `NotSupported` with prefixed target (`field:x`), never `[]`; `type`, `parent` supported.
- [x] TP-81 [T10] `get_context(item, stage)` → exactly stage projection + declared parent projection; no parent sections without a declaration; unknown item/stage → `not-found`.
- [x] TP-82 [T10] `get_work_item` → type, parent, children `{id, type, state}`, reconcile with severity (blocking, warnings, store warnings).
- [x] TP-83 [T10] `get_derived_state` returns rule names from definition.
- [x] TP-84 [T10] Role → tools from the sample (every stage role, `human`): `claim_next` iff owns a stage of any type; `submit` iff on any transition (`rollup` excluded); `check_file_scope` iff owns a stage on a file-scoped type; `answer_decision` answer roles only; read tools, `raise_flag`, `ask_decision` for agent roles.
- [x] TP-85 [T10] CallTool for unlisted tool → `role-denied`; reader substitute `DidNotReceive`.
- [x] TP-86 [T10] Every `ViolationCode` maps to a tool error; exception → tool error without stack trace/internal paths.
- [x] TP-87 [T10] T10 build exposes no write/enforcement tool for any role.
- [x] TP-88 [T10] Missing/unknown `--role`, `--role rollup`, or missing `--actor` → startup fails, no tools served.
- [x] TP-89 [T10] `ItemContextLoader`: parent, ancestors up to `MaxDepth` (bound from config, default 8, validated at startup), direct children, deps; a parent cycle terminates; missing parent → null parent (reconcile `illegal-child`).
- [x] TP-283 [T10] Query by parent → direct children with type (typed and legacy-embedded), no grandchildren.
- [x] TP-390 [T10] Settings read only from the install folder: `appsettings.json` next to the binary used; one planted in the working directory ignored (no redirect, no key leak).
- [x] TP-391 [T10] Store refused/DNS/TLS/timeout/401/403/5xx on any read → `store-unavailable` tool error; text carries no store URI, API key or exception type; cause logged.
- [x] TP-392 [T10] Actor id: plain token (letters, digits, `.`, `_`, `-`; ≤ 64) starts; whitespace, newline, wikilink, path, non-ASCII, 65 chars → `rejected:actor`, no tools served.
- [x] TP-393 [T10] Definition, role and actor loaded before the stdio transport starts (also with concurrent service start requested); failure → nothing served.

T11 — writer
- [ ] TP-90 [T11] PATCH order: sections, activities, relations, decisions, lease, transitions, `status` last.
- [ ] TP-91 [T11] First PATCH carries `expected`; 412 → `precondition-failed`, zero further PATCHes.
- [ ] TP-92 [T11] 5xx mid-sequence → stops; re-read shows torn-write reconcile violation.
- [ ] TP-93 [T11] Each later PATCH carries a fresh token (PATCH `version` or re-GET per F-9).
- [ ] TP-94 [T11] List fields (`decisions`, `activities`, `transitions`, relations, `scope`) written via whole-field `replace`.
- [ ] TP-95 [T11] Each relation kind written → read (T9) → same kind, stored `"[[id]]"`.
- [ ] TP-96 [T11] Empty `PendingChanges` → no HTTP call.
- [ ] TP-97 [T11] Section/activity/decision text containing `\n## X` or `\n---` cannot create a heading or break frontmatter.
- [ ] TP-98 [T11] `Created` → rendered note → `CreateNoteAsync`; read back (T9) equals the created item; existing id → `already-exists`, nothing written.
- [ ] TP-99 [T11] Legacy note save (undecorated) → `rejected` (`legacy-format`), zero writes.
- [ ] TP-287 [T11] `references` and `child` never written; `parent`, `type` never PATCHed after create.

T12 — enforcement: claim, flags, decisions
- [ ] TP-100 [T12] Claim any type: only items in a stage state the role owns, no foreign live lease, parent in `ParentStates`; lease `(actor, now + duration)`; no state change; one save.
- [ ] TP-101 [T12] `claim_next(role)` ≠ session role → `role-denied`, nothing written.
- [ ] TP-102 [T12] Order: top-level by own priority; children by parent priority asc, unset last, then natural child id (`-T2` before `-T10`); several stages tried in definition order.
- [ ] TP-103 [T12] Result `{item, type, parent, fileScope?, leaseExpires}`; `parent` null top-level; `fileScope` only for file-scoped types.
- [ ] TP-104 [T12] Re-claim with own live or own expired unstolen lease → same item, expiry refreshed, no second lease; parked held item not returned.
- [ ] TP-105 [T12] Own lease stolen → next claim gets a different ready item or `no-ready-task`.
- [ ] TP-106 [T12] No ready item → `no-ready-task` listing every candidate + reasons (dep id + state, parent state, lease holder); writer `DidNotReceive`.
- [ ] TP-107 [T12] Save 412 on claim → `precondition-failed`, no retry, nothing assigned.
- [ ] TP-112 [T12] `raise_flag` on every type and state (incl. park, terminal), no lease → id reserved without token, one flag note (flag type, initial state, parent = item, `<item>-F<n>`); item note gets only `next-child` (state, lease, rest unchanged); returns flag id. Reserve exhausted → `precondition-failed`, no flag note.
- [ ] TP-113 [T12] `ask_decision` by lease holder from every stage state of every type → own park + decision + transition, one save, lease unchanged; on a child only that child is written; non-holder → `lease-held`; parked/terminal → `illegal-transition`; zero saves on reject.
- [ ] TP-114 [T12] Human `answer_decision` → answer/by/at, pre-ask state, transition record, one save, leases unchanged; holder's next `claim_next` returns the item; once its lease expires, another actor can claim it.
- [ ] TP-115 [T12] `answer_decision` as agent → `role-denied`; on non-parked item → `illegal-transition`; zero saves both.
- [ ] TP-116 [T12] No tool path can persist a state absent from the item's type.
- [ ] TP-119 [T12] Blocking reconcile: `claim_next`, `ask_decision` rejected with the reconcile violations, zero saves; `raise_flag`, `answer_decision` still accepted. Warning-only blocks nothing; first transition on an untracked item → next read clean.
- [ ] TP-290 [T12] `raise_flag`: create collision → `precondition-failed`; create failure after reserve → gap, next flag skips it; blank text/category → `schema-invalid` before domain commands (F-27); flag under a flag works.
- [ ] TP-291 [T12] `raise_flag` twice → `-F1`, `-F2`; on a legacy note with embedded F-1…F-35 → `-F36`.
- [ ] TP-292 [T12] Two actors claim two ready siblings concurrently → both leased; parent note not written.
- [ ] TP-293 [T12] Task not claimable while story ≠ `in-progress` (reason names parent state); C4 example via `claim_next`: T1 `in-review` → dev gets T2, T3 listed blocked.
- [ ] TP-294 [T12] Candidate with blocking reconcile (`uncommitted-child`, `illegal-child`) → never claimed, listed with those violations.
- [ ] TP-295 [T12] `ask_decision` blank question → `schema-invalid` before domain commands (F-27).
- [ ] TP-296 [T12] Claim of a legacy embedded child → parent family migrated first (T16 decorator), lease written on the child's new note; parent's own state unchanged (F-38).
- [ ] TP-357 [T12] Review child not claimable while story ≠ `in-review` (reason names parent state); story `in-review` → each claimable only by its own reviewer role; code- and security-review claimed concurrently → both leased, story note unwritten.

T13 — file scope (policy; hook verb tests in `T/Mcp/Cli/`)
- [ ] TP-120 [T13] Match → allow; no match → `out-of-scope`, message has path + every scope glob.
- [ ] TP-121 [T13] `../x`, `/etc/x`, `C:\x`, `C:x`, `\\srv\s\x`, `a/../../x` → `path-outside-root`; `a/./b/../c` → `a/c` then matched.
- [ ] TP-122 [T13] `\` → `/` before matching; `a//b` collapses.
- [ ] TP-123 [T13] Type without file scope, empty scope, no claim, other holder, own expired → `no-file-scope`.
- [ ] TP-124 [T13] Case mismatch → `out-of-scope`.
- [ ] TP-125 [T13] `IGlobMatcher` substitute never receives a path with `..`, `.`, `\` or a leading `/`.
- [ ] TP-126 [T13] Hook verb: allow → exit 0; out-of-scope, no claim (`no-file-scope`), store fault, any exception → exit 2 + reason on stderr. No test path yields any other exit code.
- [ ] TP-127 [T13] Hook verb resolves the claimed item = `--actor`'s live lease on a file-scoped item; leases on unscoped types ignored; > 1 → exit 2, not first-match.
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
- [ ] TP-146 [T15] Two concurrent claims of one item → one lease; loser `precondition-failed`.
- [ ] TP-147 [T15] Human hand-sets `status: reviewed` → read returns `undeclared-state` reconcile; next submit rejected.
- [ ] TP-148 [T15] Claim, claim again, submit → same item twice, then released.
- [ ] TP-149 [T15] Two sibling tasks claimed and submitted concurrently → both succeed.
- [ ] TP-300 [T15] Review child with 3 findings → 3 finding notes under it + activity; one finding `fixed`; other findings and the activity byte-identical.
- [ ] TP-301 [T15] Task review `activity-records` → records on the activity, no notes; `needs-revision` until the resolving stage is accepted.
- [ ] TP-302 [T15] Last task `done` advances the story (`tasks-complete`, role `rollup`); story → `done` with an open finding, or a review not `passed`, rejected naming it.
- [ ] TP-303 [T15] Item 412 after child creates → children uncommitted (blocking on themselves, ignored by gates, listed); next submit's ids skip them.
- [ ] TP-304 [T15] Legacy fixture (this note at 3a61955): read → typed children; first write converts; fault at each migration step → re-read loses nothing; re-run after marker expiry completes.
- [ ] TP-305 [T15] Two concurrent creates of one id → one note, other `already-exists`; no temp note after sweep.
- [ ] TP-306 [T15] Ask → answer on a child task; story and sibling notes byte-identical.
- [ ] TP-307 [T15] Two concurrent claims on siblings of one legacy parent → one succeeds, other `precondition-failed`; its re-claim succeeds on the migrated notes (F-38 residual).
- [ ] TP-330 [T15] Concurrent `raise_flag` ×2 on one item → distinct ids, both flag notes intact, item state/lease unchanged (F-45).
- [ ] TP-331 [T15] Concurrent submits creating children under one item → one commits; loser `precondition-failed`, zero creates.
- [ ] TP-332 [T15] Two concurrent migrations of one legacy parent → one marker wins; loser `precondition-failed`, zero creates; end state as one unfaulted run.
- [ ] TP-333 [T15] Stale migrator: A's marker expires mid-step 2, B takes over and completes; A's next write → renewal fails, zero further writes; A's create on an id B made → `already-exists`, note unchanged (F-48).

T16 — legacy micro-migration
- [ ] TP-160 [T16] Step 1: version ≠ expected, or live `migration` marker (`expires` > now) → `precondition-failed`, zero POST/MOVE/PATCH; expired marker (`expires` == now incl.) → proceeds; marker PATCH `{op, expires = now + LeaseDuration}` ifMatch = expected → t1; marker PATCH 412 → `precondition-failed`, zero creates.
- [ ] TP-161 [T16] Step 2: each embedded child → `CreateNoteAsync`; `already-exists` + equal → no write; differs → token-checked PATCH to the embedded values.
- [ ] TP-162 [T16] Step 3: verify-read mismatch → stop before step 4; parent body byte-identical, only `migration` added.
- [ ] TP-163 [T16] Step 4: PATCH (ifMatch = latest chained token, after renewals) replaces `## Tasks`/`## Flags` with `- [[<child-id>]]` lists, then `type` last; 412 (e.g. id reserve on the parent mid-migration) → `precondition-failed`, child notes kept, parent legacy; re-run after marker expiry completes; reserved ids above embedded ids.
- [ ] TP-164 [T16] Step 5: original change set applied to the parent with a fresh token, or to the child's new note when the save targeted an embedded child.
- [ ] TP-165 [T16] Fault after every HTTP call (marker PATCH, each child create, verify, between the step-4 PATCHes, step 5) → re-read: each embedded child readable exactly once with unchanged fields; re-run before marker expiry → `precondition-failed`, zero writes; after expiry completes to the same end state as an unfaulted run.
- [ ] TP-166 [T16] Re-run on a converted note (marker kept) → zero migration writes; on a half-migrated note after marker expiry → completes (F-40).
- [ ] TP-167 [T16] Only the touched item and its embedded children convert; zero HTTP to other legacy notes.
- [ ] TP-168 [T16] Parent with `legacy-unparseable` → save rejected, zero writes (no partial migration).
- [ ] TP-169 [T16] Composition root resolves `IWriter<WorkItemId, WorkItem>` as `MigratingWorkItemWriter` over the T11 writer.
- [ ] TP-320 [T16] `MigrationOptions.LeaseDuration` default 5 min; ≤ 2 × `ObsidianOptions.Timeout` → invalid at startup.
- [ ] TP-321 [T16] Two migrators on one legacy parent (fake handler) → one marker PATCH wins; loser `precondition-failed`, zero POST/MOVE.
- [ ] TP-322 [T16] Token-checked marker renewal PATCH (chained token) before each step-2 write; renewal 412 → `precondition-failed`, zero further POST/MOVE/PATCH (F-48).
- [ ] TP-317 [T16] `MigratingChildIdAllocator` on a legacy parent or embedded child (`raise_flag`/submit with children) → family migrated first (AC H8), counter written on the target's note; live marker → `precondition-failed`, zero creates; with `expected` → migrated, then `precondition-failed` (F-47).

T17 — enforcement: submit + rollups
- [ ] TP-108 [T17] Submit failing schema + guard + lease + gate → all reasons; zero saves, zero creates.
- [ ] TP-109 [T17] Valid single-note submit → one save: new state, record with `at` from `TimeProvider`, lease released.
- [ ] TP-110 [T17] Child task submit → task note only: target state, lease cleared, record; parent written only by an advance.
- [ ] TP-111 [T17] Submit without own live-or-unstolen lease → `lease-held`, zero saves.
- [ ] TP-117 [T17] Accepted submit applies the output map in the commit save (sections, activities, relations); review clean/findings → `get_derived_state` `reviewed`/`needs-revision`; rejected submit applies nothing.
- [ ] TP-118 [T17] `resolves: [review-pass]` resolves the item's unresolved activity in the commit save; `needs-revision` clears; other kinds and items untouched.
- [ ] TP-170 [T17] Save order: reserve on the item (expected t0, single attempt) → t1; new children (`expected: null`); updated children (own tokens); item with t1 + record `op`; then parent advance. Reserve 412 → `precondition-failed`, zero creates. Create failure after reserve → item not saved; next submit's ids skip the gap.
- [ ] TP-171 [T17] Every child carries `Origin(op, stage)`; `op` equals the item record's `op` (fake `IOperationIdSource`).
- [ ] TP-172 [T17] Item 412 after child creates → `precondition-failed` listing uncommitted child ids; each reads `uncommitted-child`; ids not reused.
- [ ] TP-173 [T17] Child create `already-exists` or fault → item not saved.
- [ ] TP-174 [T17] Update of own-stage child in initial state → token-checked child save; stale child token → `precondition-failed`, item not saved.
- [ ] TP-175 [T17] `child-items` review with N findings → N finding notes (`-R1..RN`, initial state, parent = item) + activity, one operation; `clean` → none.
- [ ] TP-176 [T17] `activity-records` review → records on the activity, zero creates.
- [ ] TP-177 [T17] Story → `done` with an open finding → `rollup-blocked` naming finding id + state; zero saves.
- [ ] TP-178 [T17] Last task → `done`: task committed, story + siblings re-read, `tasks-complete` fired with role `rollup` + record, parent saved with fresh token; non-last → no parent save.
- [ ] TP-179 [T17] Advance parent save 412 or policy rejection → task write stands, submit succeeds, parent reads `unfired-rollup`.
- [ ] TP-180 [T17] Two last-sibling commits race → story moved exactly once, one record; loser's parent save fails on token.
- [ ] TP-181 [T17] Blocking reconcile on the item → submit rejected with those violations, zero saves.
- [ ] TP-182 [T17] Blank output text → `schema-invalid` before domain commands (F-27).
- [ ] TP-183 [T17] Flag item moves only via flag-type transitions by their roles; other role → `role-denied`.
- [ ] TP-184 [T17] One finding moved (`fixed`) → siblings, parent, review activity unchanged.
- [ ] TP-186 [T17] Any child write → saves only that child (+ optional advance); siblings never written.
- [ ] TP-358 [T17] Review with 2 findings: one `fixed` → no advance; both terminal → review `pending` via one `findings-resolved` (`rollup`) record; same role re-claims; round-2 findings alone gate `passed` (round-1 terminal findings ignored); submit `clean` with a round-2 `open` finding → rejected naming it.
- [ ] TP-359 [T17] One review `findings` → story derived `needs-revision`, other review (incl. `passed`) state, lease, note unchanged (no reset effect, F-54); human `done` with a review not `passed` → `rollup-blocked` naming it; both `passed` → accepted.
- [ ] TP-360 [T17] F-55 (pending architect design): reset effect on trigger X for types T, class C → S; X fires → every T child in a class-C state moves to S in the same save, one record each; other types/states untouched; parent gate rejects until they pass again.

T18 — child id allocation
- [ ] TP-310 [T18] Reserve with token: GET → one PATCH `next-child` (whole-object replace, ifMatch = token); block `[start, start + count)` per suffix; new token returned; 412 → `precondition-failed`, exactly one PATCH.
- [ ] TP-311 [T18] Reserve without token: 412 ×k (k < `MaxAttempts`) → re-read each time, succeeds; ×`MaxAttempts` → `precondition-failed` naming parent + attempts; each delay in [0, min(`MaxDelay`, `BaseDelay` × 2^(i−1))] (fake `TimeProvider`, seeded `Random`); no sleep after the last attempt.
- [ ] TP-312 [T18] `IdAllocationOptions`: defaults 5 / 50 ms / 1 s; `MaxAttempts` < 1, `BaseDelay` ≤ 0, `BaseDelay` > `MaxDelay` → each invalid, all reported, startup fails.
- [ ] TP-313 [T18] Start: migrated family (F1…F35 notes, no counter) → F36; new parent → 1; counter < hand-made child → child + 1; counter above existing → counter; several suffixes in one reserve → per-suffix blocks; unreserved suffixes keep their values.
- [ ] TP-314 [T18] Reserve writes only `next-child`: zero POST/MOVE/DELETE; state, lease, sections unchanged. Undecorated reserve on a legacy note → `legacy-format`, zero writes (F-47).
- [ ] TP-315 [T18] Concurrent reserves on one parent (fake handler, no token, 100 iterations) → disjoint blocks, none lost.
- [ ] TP-316 [T18] Malformed `next-child` (non-object, non-integer, negative) → start still > every existing child n; bounded failure, never unhandled exception. Composition resolves `IChildIdAllocator` + `ChildIdReservation` with bound options.

T19 — report unification
- [ ] TP-340 [T19] One report type: `Versioned<T>.StoreReport` and `Reconcile` output share it; TP-08, TP-43 still pass.

### Non-functional goals

Boundaries
- Lease and migration marker `now == expires`; retry attempts `MaxAttempts` − 1 vs `MaxAttempts`; `next-child` absent/below/above existing;
  priority unset/tied/non-integer; 0/1/many children (gate `Min`, advance needs ≥ 1), candidates, findings, decisions, transitions; child id `n` 9 → 10; hierarchy depth `MaxDepth` vs `+1`; temp note age == `TempNoteMaxAge`; sweep at interval edge; empty scope/section/spec/output map part.

Negative paths
- Every `ViolationCode` produced by at least one test; every rejecting path asserts zero saves and zero creates (writer substitute `DidNotReceive`).

Idempotency / re-entry
- Re-claim → same item (TP-104, TP-148).
- `answer_decision` twice → second `illegal-transition`. Replayed submit with old token → `precondition-failed`.
- `raise_flag` twice → two flags (not idempotent by design; pinned).
- Create of an existing id → `already-exists`, never overwrite (TP-268, TP-98).
- Migration re-run, incl. after every injected fault → same end state (TP-165, TP-166).
- Reads never write, including reconcile, legacy parse and union reads (reader-only paths assert no PATCH/POST/MOVE/DELETE; sweep excepted).

Concurrency (fake handler with versioned notes, 412 on stale, MOVE 409 on existing; `Task.WhenAll` + barrier, 100 iterations)
- Same-item claim race → exactly one lease.
- Sibling claims/submits → both succeed (per-note tokens); parent unwritten.
- Rollup race: two last-sibling commits → exactly one parent move, fire never lost (post-commit re-read).
- Child creates vs parent's agent editing the parent → item 412, children uncommitted, no data lost.
- Two creates of one id → one note (fake MOVE atomic; live atomicity is the F-9 gate).
- Migration vs concurrent write on the legacy parent → one loses on token at step 1 or 4; no child lost.
- Steal vs owner renewal on expired lease → one owner.
- Submit vs human edit; `answer_decision` vs agent `ask_decision` → one write, other `precondition-failed`.
- No auto-retry anywhere except the token-less counter reserve (handler call count).
- Child create vs concurrent parent save (claim/submit) → parent save `precondition-failed` (accepted F-45 cost), counter never lost.

Fuzz (seeded-random xUnit theories, seed in test name; invariant: `Failed`/violation or bounded fault, never hang, crash, or partial result)
- YAML definition: key drop/dup, wrong types, deep nesting, anchor/alias bomb, custom tags, BOM, tabs, CRLF, non-UTF-8, oversized; random type graphs (state names shared across types, `"*"` anywhere, scalar vs list unions, gates/advances on random type/state pairs, missing/duplicate suffixes). Invariant: loads only if every load invariant re-checks true.
- Typed frontmatter: missing or unterminated fence, `---` in body, duplicate keys, `lease`/`origin`/`parent`/`transitions` wrong shape, wikilink variants, bare ids, headings in code fences, setext and duplicate headings.
- Legacy embedded bullets: mutated task/flag bullets (missing `**`, unbalanced parens, extra/missing fields, nested bullets, link bullets, CRLF, unicode, very long lines, duplicate `## Tasks`, heading in code fence). Invariant: each bullet → one full child or `legacy-unparseable`, never a partial child.
- Temp note names for the sweeper: random names → only well-formed expired ones deleted.
- `next-child` frontmatter: random shapes/values → start > every existing child n, or bounded failure.
- Path normalization/glob: generated from {`a`, `.`, `..`, `/`, `\`, `:`, `C:`, `~`, `%2e%2e`, NUL, trailing dot/space, unicode dot lookalikes}. Invariant: `path-outside-root`, or a normalized path with no `.`/`..` segment, not rooted; allow ⇒ glob matches the normalized path. `%2e%2e` stays literal.
- Hook stdin: truncated/oversized JSON, wrong types, extra fields → exit 2 or a valid decision, never exit ≠ 0/2.

Reconcile of human edits (annotated on read, never auto-fixed, never persisted by a read)
- Status → undeclared or other type's value; declared but unreachable; transitions hand-deleted; last `to` ≠ status; decision vs park mismatch; malformed lease.
- `parent` → missing id, disallowed type, self, cycle; `type` removed or changed; parent hand-set past a gate (story `done` with open task); child note deleted.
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
- **AGENTWF-US-001-T2**: Domain primitives. status: done (Rev 6 rework reviewed clean; reopened Rev 6;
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
- **AGENTWF-US-001-T3**: `WorkItem` aggregate. status: done (Rev 6 rework + relation guard fix reviewed clean) (reopened
  Rev 6; additive only, deletions are in T4).
  - `Type`, `Parent`, `Scope`, `Origin`; `WorkItem.Create` + `Created`
    change; `Release`, `Retitle`, `SetScope`; `TransitionRecord.Op`;
    `Activity.Findings` + `FindingRecord`; `SetRelations` rejects
    `parent`/`child`.
  - scope: `D/WorkItems/**`, `T/Domain/WorkItems/**`.
  - depends-on: [[AGENTWF-US-001-T2]]
- **AGENTWF-US-001-T4**: `WorkflowDefinition` as a type registry. status: done (Rev 6 rework + review fixes reviewed clean) (reopened Rev 6; supersedes the F-29/F-30 reopen list).
  - `ItemTypeDefinition`, `StateDefinition` (+ `SatisfiesDependencies`,
    `SatisfiesSiblings`), `StageDefinition` (+ `ParentProjection`,
    `ParentStates`, `Review`), `ReviewSettings`, `FeedbackMode`,
    `OutputMap.Children`, `ChildRule`, `GateRule` (`ChildTypes`),
    `AdvanceRule`,
    `Quantifier`, `StateSelector` + `StateClass` (F-36/F-37),
    `DerivedStateRule` + `DerivedCondition`, `FlagType`,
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
- **AGENTWF-US-001-T5**: Policy for typed items. status: done (Rev 6 rework + review fixes reviewed clean) (reopened
  Rev 6; 5ccd8c0 review findings folded in).
  - `ItemContext`; `Evaluate` with gates (`rollup-blocked`);
    `EvaluateAdvance`; selector resolution per child type; `Readiness`; `Reconcile` (new codes, chain
    continuity `records[i].From == records[i-1].To`, uncommitted child,
    persisted gate break, `unfired-rollup`); `Derive` with conditions;
    `OutputApplier` → `SubmitPlan` (children, review feedback modes);
    `OutputKeys` consts for every wire key; `ChildIds`.
  - F-45: `ChildIds.Start`/`Format` (replace `Next`); applier emits
    `ChildDraft` (no id) + `Materialize(id)` (Policy › OutputApplier).
  - scope: `D/Policy/**`, `T/Domain/Policy/**`.
  - depends-on: [[AGENTWF-US-001-T4]]
  - Review carry-over (T2 review): back `ReconcileReport` with `ValueList`
    (value equality, null-guarded, copied) or share one report type with
    `StoreReport` (DRY); rename/drop `ValueListTests.cs:37` misnamed test.
  - Review carry-over (T4 review): `Reconciliation.cs` builds its own
    `undeclared-type` violation (target = item id) instead of reusing
    `TypeOf`'s (target = type name) — reuse one.
  - T5 decisions: `WorkflowPolicy.CheckReadiness(.., HierarchyOptions)`;
    `HierarchyOptions.MaxDepth` default 8; `ItemContext(Item, Ancestors,
    Children, StoreReport)`, `Parent` = `Ancestors[0]`; readiness failures
    → new code `not-ready` (adds `D/Primitives/ViolationCode.cs` to
    scope); `PermittedTriggers(ctx)` applies gates to transitions without
    `when`; `ItemTypeDefinition.Initial` non-null; finding shape per
    feedback mode (Technical Direction › Policy).
- **AGENTWF-US-001-T6**: Persistence ports. status: done (Rev 6 rework reviewed clean).
  - `IWriter.SaveAsync` `expected` nullable (create); `WorkItemFields.Type`,
    `.Parent`; `ChildOf`; `RelationTo(parent|child)` → `not-supported`.
  - scope: `D/Persistence/**`, `T/Domain/Persistence/**`.
  - depends-on: [[AGENTWF-US-001-T3]]
- **AGENTWF-US-001-T7**: Definition adapter. status: done (reviewed clean incl. security).
  - `I/Workflows/`: `YamlWorkflowDefinitionReader`, `workflow.schema.json`
    (typed model; scalar-or-list unions), `WorkflowOptions`,
    `OutputSchemaGuard`, `GuardResolver`, `MermaidExporter` (per type +
    hierarchy), `StateKind`/`Quantifier`/`FeedbackMode`/`StateClass`
    parse (F-27); `StateSelector` scalar/list/`{class}` union.
  - Samples: `samples/kanban.workflow.yaml` (4 types fully declared per
    Technical Direction, both feedback modes, class-selector gates incl.
    F-33, advance, derived rules, `human` answer), `samples/schemas/*.json`.
  - scope: `I/Workflows/**`, `samples/*.yaml`, `samples/schemas/**`,
    `T/Infrastructure/Workflows/**`.
  - depends-on: [[AGENTWF-US-001-T5]], [[AGENTWF-US-001-T6]]
  - Review fixes (orchestrator decisions 2026-09-26): output-schema guard
    only on transitions whose roles include the stage role (no double
    guard; test obsolete from a staged state); sample kanban follows
    `.agents/pipeline.md` (dev claim starts `in-progress`, human confirms
    `done`, code- + security-reviewer on `in-review`, any role may
    obsolete); reuse T9's shared YAML pre-scan guard (depth/size/complex
    keys) and catch deep-nesting JSON conversion; keep `output-schema`
    paths inside the definitions folder.
  - F-51 (config only; no new deps): sample + schemas per Technical
    Direction › Review children: `code-review`/`security-review` types,
    pairs, finding type (`fixed` terminal, no `verified`), story review
    stage/transitions removed, gates/advances/derived rules;
    `schemas/review-pending.json` replaces `story-in-review.json`;
    `story-defined.json` requires each review type child. Update
    `SampleDefinitionTests`.
- **AGENTWF-US-001-T8**: Obsidian transport. status: done (Rev 6 create path, F-43/F-44, review fixes reviewed clean incl. security) (reopened Rev 6, create path merged c427723; reopened again for F-43/F-44; prior reopens reviewed clean incl. security).
  - `CreateNoteAsync(id, markdown)`: POST temp → MOVE no-overwrite; 409 →
    DELETE temp, `already-exists` (Technical Direction › Obsidian layout).
  - `TempNoteSweeper`; `ObsidianOptions` `TempFolder`, `TempNoteMaxAge`,
    `TempSweepInterval` + validation (≠ `NotesFolder`, doesn't contain
    it; subfolder of it valid; F-41).
  - Fitness: `PUT` never; POST/MOVE only inside `CreateNoteAsync`; DELETE
    only on `TempFolder` paths.
  - scope: `I/Obsidian/Transport/**`, `T/Infrastructure/Obsidian/Transport/**`,
    `T/Architecture/StoreWriteFitnessTests.cs`.
  - depends-on: [[AGENTWF-US-001-T2]]
  - Reopened for (F-43/F-44): create writes a per-create nonce into the
    temp note frontmatter; after MOVE re-read the final note and compare —
    mismatch → `already-exists` (detection only, F-45: can't prevent or
    always see an overwrite); default `TempFolder`
    `_agentworkflow/tmp` (non-dot, still excluded from queries/search);
    validate `TempNoteMaxAge` > 2 × `Timeout` (sweep must not delete an
    in-flight temp note).
  - Carry-overs (F-45, orchestrator): sweep errors other than
    cancellation never fail a create; log swallowed cleanup errors (sweep,
    temp DELETE); `permanent` DELETE for temp notes if the F-9 live check
    confirms support (trash pile-up), else keep plain DELETE; reword overstated nonce comments
    (`CreateNonce.cs:83-84`) to detection only.
- **AGENTWF-US-001-T9**: Obsidian reader. status: done (reviewed clean incl. security, after 3 revision rounds).
  - `ObsidianWorkItemReader`, `WorkItemNoteMapper` (typed layout),
    `JsonLogicTranslator` (+ `type`, `parent`), capabilities; version GET
    before note GET; `SearchHit.Filename` re-validated (F-27); hits not
    directly in `NotesFolder` (incl. `TempFolder`) dropped. Mapper
    accepts and ignores `next-child`, `migration`, `aw-create-nonce`
    (F-45).
  - Multiple parent values: `Parent` = first; each extra emitted as a
    `parent` relation (reconcile → `illegal-child`, TP-235). Never drop.
  - Legacy read: `LegacyNoteParser`, `LegacyReadingOptions`
    (`TypeByIdPattern`, `TaskType`), embedded ∪ note children, link
    bullets (F-40), query merge, store warnings.
  - scope: `I/Obsidian/Reading/**`, `I/Obsidian/Legacy/Parsing/**`,
    `T/Infrastructure/Obsidian/Reading/**`,
    `T/Infrastructure/Obsidian/Legacy/Parsing/**`.
  - depends-on: [[AGENTWF-US-001-T6]], [[AGENTWF-US-001-T8]]
- **AGENTWF-US-001-T10**: Read path end to end. No write tools. status: done (reviewed clean incl. security).
  - `A/`: `IActorContext`, `ItemContextLoader` (parent, ancestors ≤
    `MaxDepth`, children, deps; shared by T12, T13, T17), read use cases,
    role → tools map.
  - `M/`: `ActorContext`, read tools (type/parent/children, parent
    projection), ListTools/CallTool filters, `Outcome` → tool-result
    mapper, DI composition (`HttpClient.Timeout = InfiniteTimeSpan`, F-26).
  - Bind `HierarchyOptions` (`MaxDepth`, default 8) from config +
    validation.
  - scope: `A/*.cs`, `A/Reading/**`, `A/Context/**`, `M/*.cs`,
    `M/Tools/Reading/**`, `M/Composition/**`, `T/Application/Reading/**`,
    `T/Application/Context/**`, `T/Mcp/Reading/**`.
  - depends-on: [[AGENTWF-US-001-T5]], [[AGENTWF-US-001-T7]],
    [[AGENTWF-US-001-T9]]
- **AGENTWF-US-001-T11**: Obsidian writer. status: done (writer; lean review fix: section match by level). Gate:
  F-9.
  - `ObsidianWorkItemWriter`: change → PATCH in the layout order; `Created`
    → render + `CreateNoteAsync`; token chaining or re-GET (F-9); legacy
    note → `rejected` (`legacy-format`) until decorated (T16).
  - F-50/F-56: `AssigneeSet`, `PrioritySet`, record `cause` → PATCH.
  - scope: `I/Obsidian/Writing/**`, `T/Infrastructure/Obsidian/Writing/**`.
  - depends-on: [[AGENTWF-US-001-T9]], [[AGENTWF-US-001-T20]]
- **AGENTWF-US-001-T12**: Enforcement: claim, flags, decisions. status: done (lean; reviewed clean incl. security; assignment + legacy deferred).
  - `ClaimNext` (any type, held renew, ordering, `no-ready-task`),
    `RaiseFlag` (flag child; id via `ChildIdReservation`, F-45),
    `AskDecision`, `AnswerDecision`; tools.
  - F-50: `ClaimNext` assigned-to-role group first across the role's
    stages; other-role assignee skipped via readiness (Technical
    Direction › Assignment).
  - scope: `A/Enforcement/Claiming/**`, `A/Enforcement/Flags/**`,
    `A/Enforcement/Decisions/**`, `M/Tools/Enforcement/Claiming/**`,
    `M/Tools/Enforcement/Flags/**`, `M/Tools/Enforcement/Decisions/**`,
    `T/Application/Enforcement/{Claiming,Flags,Decisions}/**`.
  - depends-on: [[AGENTWF-US-001-T10]], [[AGENTWF-US-001-T11]],
    [[AGENTWF-US-001-T18]], [[AGENTWF-US-001-T21]],
    [[AGENTWF-US-001-T23]]
- **AGENTWF-US-001-T13**: File scope (item-level). status: done (reviewed clean incl. security; case-sensitive match can over-block on case-insensitive filesystems — fail-safe).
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
  status: done (lean; F-10 fallback = one session per role).
  - scope: `samples/claude-code/**`, `T/Samples/**`.
  - depends-on: [[AGENTWF-US-001-T12]], [[AGENTWF-US-001-T13]],
    [[AGENTWF-US-001-T17]], [[AGENTWF-US-001-T24]]
- **AGENTWF-US-001-T15**: Integration tests (fake Obsidian handler).
  status: done (lean; full flows through the server on FakeVault; found + fixed writer H1 bug).
  - Rev 5 cases, plus: sibling claims concurrently both succeed; review
    creates N findings, one moves alone; last task done advances the
    story; item 412 after child creates → uncommitted children blocked;
    legacy read, write converts, fault at each migration step loses
    nothing and re-run completes; concurrent claims on two legacy
    siblings → one migrates + claims, other `precondition-failed`, its
    re-claim succeeds (F-38); concurrent `raise_flag` ×2 on one item →
    distinct ids, both notes intact; concurrent submits creating children
    under one item → loser `precondition-failed`, zero creates; two
    concurrent migrations of one legacy parent → one marker wins, loser
    zero creates (F-45).
  - scope: `T/Integration/**`.
  - depends-on: [[AGENTWF-US-001-T12]], [[AGENTWF-US-001-T13]],
    [[AGENTWF-US-001-T16]], [[AGENTWF-US-001-T17]], [[AGENTWF-US-001-T24]]
- **AGENTWF-US-001-T16**: Legacy micro-migration (F-32). status: backlog.
  - `MigratingWorkItemWriter` (decorator) + `LegacyNoteConverter`: steps
    1–5 of Legacy format; idempotent; registered in the composition root.
    Claims on legacy children route through it (F-38).
  - F-45: step 1 `migration` marker (live → reject; token-checked PATCH
    → t1; step 4 chains t1); `MigrationOptions.LeaseDuration` + validation.
  - F-47: `MigratingChildIdAllocator` decorates `IChildIdAllocator`
    (Id allocation › Legacy target); registered in composition.
  - F-48: marker renewal before each step-2 write; 412 → stop.
  - scope: `I/Obsidian/Legacy/Migration/**`,
    `T/Infrastructure/Obsidian/Legacy/Migration/**`,
    `M/Composition/ObsidianMigration.cs`.
  - depends-on: [[AGENTWF-US-001-T9]], [[AGENTWF-US-001-T10]],
    [[AGENTWF-US-001-T11]], [[AGENTWF-US-001-T18]]
- **AGENTWF-US-001-T17**: Enforcement: submit + rollups. status: done (lean; review fix: inferred trigger never abandons; partial-write/race tests + Cause persistence deferred).
  - `Submit` (single and multi-note order: reserve with t0 → create →
    commit with t1, F-45; `IOperationIdSource`, review
    feedback modes, uncommitted-child result, lease release),
    `RollupAdvance` (post-commit re-read, fire, `unfired-rollup` on fail);
    `submit` tool.
  - F-51: no new code path; review children exercise generic submit +
    advance (finding commit → review `findings-resolved`). Tests per
    Technical Direction › F-51 qa lines.
  - F-56: load `EffectScope` (siblings via `ChildOf(parent)`) once the
    transition is chosen; write targets between updated children and
    item; rollup cascade worklist + visited set + `RollupOptions`
    (`MaxCascade`, validated); effects on the rollup path (Technical
    Direction › Transition effects).
  - scope: `A/Enforcement/Submitting/**`, `A/Enforcement/Rollups/**`,
    `M/Tools/Enforcement/Submitting/**`, `M/Composition/Rollups.cs`,
    `T/Application/Enforcement/{Submitting,Rollups}/**`.
  - depends-on: [[AGENTWF-US-001-T10]], [[AGENTWF-US-001-T11]],
    [[AGENTWF-US-001-T18]], [[AGENTWF-US-001-T21]],
    [[AGENTWF-US-001-T22]], [[AGENTWF-US-001-T23]]
- **AGENTWF-US-001-T18**: Child id allocation (F-45). status: done (reviewed clean incl. security).
  - `IChildIdAllocator` + `ChildIdBlock` (D/Persistence);
    `ObsidianChildIdAllocator` (GET → children via reader → PATCH
    `next-child` ifMatch); `ChildIdReservation` retry +
    `IdAllocationOptions` + validation; DI registration.
  - Per Technical Direction › Id allocation. Legacy target →
    `legacy-format`, zero writes (migration is T16's decorator, F-47).
  - scope: `D/Persistence/IChildIdAllocator.cs`,
    `D/Persistence/ChildIdBlock.cs`, `I/Obsidian/Ids/**`, `A/Ids/**`,
    `M/Composition/ChildIds.cs`, `T/Infrastructure/Obsidian/Ids/**`,
    `T/Application/Ids/**`.
  - depends-on: [[AGENTWF-US-001-T5]], [[AGENTWF-US-001-T9]],
    [[AGENTWF-US-001-T10]], [[AGENTWF-US-001-T11]]
- **AGENTWF-US-001-T19**: Unify `ReconcileReport` and `StoreReport`
  (identical shapes; DRY). status: done (StoreReport merged into ReconcileReport).
  - One type in `D/Primitives`; `Versioned<T>`, `ItemContext`,
    `Reconcile` and the T9 reader use it.
  - scope: `D/Primitives/**`, `D/Policy/**`, `I/Obsidian/Reading/**`,
    `I/Obsidian/Legacy/Parsing/**`, `T/Domain/**`,
    `T/Infrastructure/Obsidian/Reading/**`,
    `T/Infrastructure/Obsidian/Legacy/Parsing/**`.
  - depends-on: [[AGENTWF-US-001-T9]]
- **AGENTWF-US-001-T20**: Domain model for effects and assignment
  (F-56, F-50). status: done (lean; reviewed clean incl. security; reconcile/assignee parts deferred).
  - `EffectDefinition`, `EffectTarget`, `ItemField`, `IValueExpression`,
    `TransitionDefinition.Effects`, `WorkflowRoles.Effect`; invariants
    (Technical Direction › Transition effects › Load invariants),
    terminal-exit exception for `[effect]` transitions.
  - `WorkItem.Assignee`, `Assign` → `AssigneeSet`; `SetPriority` →
    `PrioritySet`; `TransitionRecord.Cause`; `ApplyTransition(.., cause?)`.
  - `ViolationCode` + `uncommitted-effect`, `unknown-assignee`.
  - scope: `D/Workflows/**`, `D/WorkItems/**`,
    `D/Primitives/ViolationCode.cs`, `T/Domain/Workflows/**`,
    `T/Domain/WorkItems/**`.
  - depends-on: [[AGENTWF-US-001-T5]]
- **AGENTWF-US-001-T21**: Domain policy for effects and assignment.
  status: done (lean; reviewed clean incl. security; reconcile/assignee parts deferred).
  - `EffectScope`, `EffectPlanner` (targets, evaluation, coercion,
    conflicts, target gates, planned-state gate check);
    `WorkflowPolicy.EvaluateEffect`; `SubmitPlan.EffectTargets`;
    `OutputApplier` hands off to the planner.
  - Readiness: assigned elsewhere → `not-ready` naming assignee.
    Reconcile: `uncommitted-effect`, `unknown-assignee` warnings.
  - `WorkItemFields.Assignee`.
  - scope: `D/Policy/**`, `D/Persistence/WorkItemFields.cs`,
    `T/Domain/Policy/**`, `T/Domain/Persistence/**`.
  - depends-on: [[AGENTWF-US-001-T20]]
- **AGENTWF-US-001-T22**: Effects in the definition adapter. status: done (lean; reviewed clean incl. security).
  - `dotnet add` json-everything `JsonLogic`; `JsonLogicExpression`,
    `JsonLogicExpressionCompiler` (allowlist walk, `var` roots, depth);
    `WorkflowOptions.ExpressionOperators` + validation; DTO/mapper
    `effects`; `workflow.schema.json` (`effects`, target enum,
    scalar-or-list `types`, `states` selector, `set` map).
  - Sample unchanged (no effect); `all` fixture built from sample YAML
    tree in tests. Fitness test: `D`/`A` name no sample values.
  - scope: `I/Workflows/**`, `T/Infrastructure/Workflows/**`,
    `T/Architecture/ProcessNeutralityFitnessTests.cs`.
  - depends-on: [[AGENTWF-US-001-T20]], [[AGENTWF-US-001-T7]]
- **AGENTWF-US-001-T23**: Obsidian mapping for assignee and effect
  records. status: done (reviewed clean incl. security).
  - `WorkItemNoteMapper`: `assignee` frontmatter, record `cause`;
    `JsonLogicTranslator` `assignee` field; capabilities.
  - scope: `I/Obsidian/Reading/**`, `T/Infrastructure/Obsidian/Reading/**`.
  - depends-on: [[AGENTWF-US-001-T20]]
- **AGENTWF-US-001-T24**: `assign` tool (F-50). status: done (reviewed clean incl. security; assign = roles that can answer decisions).
  - `A/Enforcement/Assignment/Assign` (read, validate role, one
    token-checked save); human-only entry in the role → tools map;
    `assign` tool.
  - scope: `A/Enforcement/Assignment/**`,
    `M/Tools/Enforcement/Assignment/**`, role → tools map file (T10),
    `T/Application/Enforcement/Assignment/**`,
    `T/Mcp/Enforcement/Assignment/**`.
  - depends-on: [[AGENTWF-US-001-T10]], [[AGENTWF-US-001-T11]],
    [[AGENTWF-US-001-T21]], [[AGENTWF-US-001-T23]]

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
    temp note; does DELETE support permanent (no trash) removal?
  - F-45: `replace` of object values `next-child` and `migration` (same
    question as `lease`); the PATCH's new version chains to the commit. Non-atomic → re-plan create before T11.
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
- **F-36** (resolved, qa, goal-deviation): sample finding rules reinterpret
  "non-terminal finding" (AC Rollups 2, Derived state 1) as state `open`
  (+ `fixed` in the gate). A `fixed` finding reads neither `reviewed` nor
  `needs-revision` per AC; a finding parked in its type's park (it has
  stages, so it has one) passes `none-in: [open, fixed]`, so the story can
  reach `done`. Finding and flag types are `...` in Technical Direction:
  states, terminal set, stages/roles undeclared, so AC Rollups 2, Review
  feedback 4, Flags 3, Structure 4 aren't traceable. Blocks test-planned.
  Resolved 2026-09-26 (architect): gates/derived use `StateSelector`
  classes (`terminal`/`non-terminal`/…); task, finding, flag fully
  declared in the sample (T4, T5, T7).
- **F-37** (resolved, qa, design-gap): F-33 sample gate `child: [task,
  finding]` with one mixed state list (`done` … `verified`, `wont-fix`)
  vs load invariant "states declared in the right type" (another type's
  state → `undeclared-state`). Per-child-type semantics undefined: split
  per type or define union rule. Blocks test-planned.
  Resolved 2026-09-26 (architect): gate uses `{class: terminal}`, resolved
  per child type; `States` selector over a mixed list fails load.
- **F-38** (resolved, qa, design-gap): legacy embedded children share the
  parent token. Two concurrent claims on siblings of one legacy parent:
  first micro-migrates, second fails step 1 (`precondition-failed`) —
  contra AC Types and hierarchy 6 ("both succeed"). Needs a legacy
  carve-out or accepted residual. Non-blocking.
  Resolved 2026-09-26 (architect): accepted residual; legacy children
  read-only, first write migrates family, loser re-claims (Legacy format,
  T15, T16). BA: AC 6 legacy carve-out.
- **F-39** (resolved, qa, scope-question): AC Persistence 1 says every
  Obsidian write is a `PATCH`; F-35 (user-approved) adds POST temp +
  MOVE + DELETE temp for create. AC wording stale; reword. Non-blocking.
  Resolved: business-analyst split P1 into P1-P4 (edit = token-checked
  partial update; create-if-absent → `already-exists`; delete temp only;
  Obsidian verb fitness). Traceability row P1 → P1-P4 is qa's.
- **F-40** (resolved, qa, design-gap): half-migrated legacy note (after the
  step-4 section PATCH, before `type`) has `- [[id]]` bullets under
  `## Tasks`/`## Flags`. Legacy parse lists only task/flag bullet shapes,
  so these read as `legacy-unparseable` (blocking) and the idempotent
  re-run is rejected. TP-281/TP-166 pin: link bullets are not
  unparseable; children come from notes. Confirm in Legacy format.
  Non-blocking.
  Resolved 2026-09-26 (architect): link bullet shape added (Legacy format, T9); re-run idempotent.
- **F-41** (resolved, qa, design-gap): `NotesFolder` `""` (vault root) is
  valid (TP-69), but `TempFolder` must not be inside `NotesFolder`, so
  every `TempFolder`, incl. the default, fails validation at root. TP-271
  needs the rule. Non-blocking (T8).
  Resolved 2026-09-26 (architect): reject = / containing `NotesFolder`; subfolder valid (Obsidian layout, T8, TP-271).
- **F-42** (resolved, qa, data-discrepancy): Work item model says a dep
  "sharing the item's parent" is a sibling; two top-level items share
  `null`. AC Claiming 3: either has no parent → non-sibling. TP-232 pins
  the AC; align the wording. Non-blocking.
  Resolved 2026-09-26 (architect): Work item model reworded to AC (both have same non-null parent).
- **F-43** (resolved, dev, design-gap): nonce key `aw-create-nonce`
  stays in the note (T9 mapper must accept it). plugin MOVE is check-then-rename
  with awaits between (`moveVaultFile`), so create-if-absent isn't atomic.
  User decision 2026-09-26: keep temp POST + MOVE, add verify-after via a
  per-create nonce; mismatch → `already-exists`. Detection only (F-45):
  can't prevent an overwrite, misses one landing after the verify; no
  reconcile check. Obsidian's rename-onto-existing behavior joins the F-9
  live gate.
- **F-44** (resolved, dev, design-gap): dot folders are likely not indexed
  by Obsidian (medium confidence), breaking MOVE/sweep from
  `.agentworkflow/tmp`. User decision 2026-09-26: non-dot default
  `_agentworkflow/tmp`; verify under F-9.
- **F-45** (resolved, code-reviewer, design-gap): plugin MOVE is
  check-then-rename, so two creates of the same child id can both "win";
  the later rename overwrites the earlier note (data loss; nonce verify
  can't prevent it). User decision 2026-09-26: allocate child ids via a
  token-checked counter on the parent (`next-child`, PATCH + `ifMatch`,
  412 → re-read + retry) so no two creates target one path. Architect:
  design allocation (incl. root items and F-32 micro-migration, whose
  deterministic child ids race the same way), assign tasks, reword the
  nonce/F-43 claims (detection only). T8 carry-overs (orchestrator
  decision): sweep errors other than cancellation never fail a create;
  log swallowed cleanup errors; consider `permanent` DELETE for temp
  notes (trash pile-up); fix overstated nonce comments
  (CreateNonce.cs:83-84).
  Resolved 2026-09-26 (architect): Technical Direction › Id allocation
  (per-suffix `next-child`, roots out of scope, migration marker); T18
  new; T5, T8, T9, T12, T15, T16, T17 updated; qa lines under Technical
  tests.
- **F-46** (resolved, architect, scope-question): AC Persistence 5 says a
  stale token fails with no automatic retry. F-45 (user decision) retries
  the token-less id reservation (`raise_flag`: counter PATCH only, no
  caller data re-applied). AC wording needs a carve-out. Non-blocking.
  Resolved 2026-09-26 (business-analyst): AC Persistence 5 split into
  four: caller write never retried; counter-only bounded jittered retry
  when caller gave no parent token; exhausted → `PreconditionFailed`, no
  child; no other retry. qa: Traceability P5 row may need the new ACs.
- **F-47** (resolved, qa, design-gap, blocking T18/T12): Id allocation doesn't
  say what reserving a child id does when the parent is a legacy note
  whose children are embedded (no own notes). AC H8 implies the family is
  migrated first; TP-317 pins that. Architect to state it.
  Resolved 2026-09-26 (architect): migrate family under marker, then reserve (Id allocation › Legacy target; T16 decorator, T16 → T18; TP-317 → [T16]). BA: AC P6 "only the counter" excludes the prior migration.
- **F-48** (resolved, qa, scope-question): AC P2 says a create never
  overwrites, but the documented F-45 residuals (a hand-made note at the
  target path; a migrator past its lease) still can. Needs a carve-out or
  an accepted residual.
  Architect 2026-09-26: TD side done (Id allocation › Overwrite guarantee;
  marker renewal, T16). BA carve-out for P2: "…the existing note is
  unchanged, except when another writer creates the same note inside the
  adapter's non-atomic create window (store limitation, F-9 gate);
  detected by the create nonce when observable."
  Resolved 2026-09-26 (BA): P2 split into MOVE-check `already-exists`, lease-renewal stop, and accepted detection-only residual pending F-9; P6 now covers pre-reserve legacy migration (F-47).
- **F-49** (open, dev, scope-question; deferred with T16 per user
  2026-09-26): legacy `## Tasks` bullets that aren't tasks (e.g. a
  `scope:` note) currently block the item as `legacy-unparseable`.
  Options: skip + keep verbatim + non-blocking warning (recommended), or
  keep blocking. Decide when legacy work resumes.
- **F-50** (resolved (design), user, scope-question → BA then architect): human direct
  assignment. User decision 2026-09-26: `assignee` frontmatter field,
  editable by hand in Obsidian, plus a human-only `assign(item,
  assignee)` MCP tool. Assignee = a role (durable); exclusivity stays with
  the lease held by the session actor (ephemeral, renewed via
  `claim_next`, expiry lets another agent of the role resume — no stale
  items). `claim_next(role)` prefers items assigned to that role; other
  roles skip them. Named actors deferred. Needs UC/AC (BA), design + task
  (architect); M2 alongside T12.
  Resolved 2026-09-26 (architect): TD › Assignment; T20/T21 (Domain), T23 (mapper), T11, T12 (claim order), T24 (`assign`).
- **F-51** (resolved, user → architect, design-gap): two reviewer roles
  (code + security) on `in-review`; a stage has one role. User decision
  2026-09-26: review child items — entering review creates one `review`
  child per reviewer role; each is claimed/passed independently; a rollup
  gate advances the parent when all reviews are clean. Architect: define
  the `review` type, creation trigger, gate, how findings attach (to the
  review child or the reviewed item), and update the sample kanban.
  Resolved 2026-09-26 (architect): type per reviewer, declared at planning, findings under the review, reopen via advance; config only (TD › Review children; T7, T17). Product calls in Open decisions.
- **F-52** (resolved, orchestrator, design-gap): a stage's own role
  obsoleting/cancelling its item no longer needs the stage output: the
  output-schema guard is not attached to transitions whose target is
  terminal and not dependency-satisfying (obsolete/cancelled). T7.
- **F-53** (resolved, architect, scope-question): F-51 sample vs ACs. AC
  Review feedback 3 says findings go "under the reviewed item"; sample
  review findings go under the review child (the item the review stage
  acts on). AC Types (sample) lists story, task, finding, flag and "one
  review stage in each feedback mode"; sample adds `code-review`,
  `security-review` and pairs. BA to reword both (TD › Review children).
  Resolved 2026-09-26 (BA): UC + ACs reworded (findings under the review stage's item; sample types/pairs; story `done` needs all reviews passed; new Review children ACs).
- **F-54** (resolved, user, design-gap): F-51 open decisions, user
  2026-09-26: review children are declared by the architect's planning
  output (min 1 per review type; claimable once the parent is
  `in-review`) — no Domain SpawnRule; after a revision only the review
  with findings reopens, passed reviews stay passed — no reset cascade.
- **F-55** (superseded by F-56, user → architect, design-gap; M2 with T17): re-review
  policy is configurable per workflow (user 2026-09-26, amends F-54):
  e.g. `re-review: failing-only | all` on the reviewed type/stage.
  Must be data-driven (user): no review-specific code. Domain provides a
  generic transition effect (e.g. on trigger X, move children of types
  [..] in state class C to state S); the workflow YAML composes it.
  `failing-only` = no rule; `all` = a reset rule. Architect: generic
  effect shape, load invariants, owning task (M2, with T17), TPs.
  Open point from BA: the sample revision trigger (`findings-resolved`)
  fires on the review child, whose children are findings; the reset must
  target siblings (via parent) or use a story-level trigger. Effect
  target selector must support self/children/siblings/parent generically.
  Superseded 2026-09-26 (architect): reset = F-56 `siblings` effect on `findings-resolved` (TD › Transition effects); sample stays `failing-only`.
- **F-56** (resolved (design), user → BA + architect, design-gap; M2 with T17,
  supersedes the narrow F-55 reset): generic transition effects. User
  decision 2026-09-26: each transition may declare `effects`, each =
  target selector (self | children | siblings | parent, filtered by type
  and state class) + `set` field assignments whose values are JsonLogic
  expressions over the item, parent, children and submitted output.
  Constraints: only declared fields (never lease or transition history);
  validated at load (fields exist, expressions parse, operators
  allowlisted — start small: var, literals, if, comparisons, and/or);
  applied in the same token-checked submit using child-first/item-last
  ordering. F-55 reset becomes a config example. Use a maintained .NET
  JsonLogic evaluator (json-everything family preferred). BA: UC/AC;
  architect: design, owning task(s), TPs.
  Resolved 2026-09-26 (architect): TD › Transition effects (port in Domain, json-everything adapter, `effect` role transitions, rollup cascade); T20–T22, T17; product calls in Open decisions.
- **F-57** (open, code-reviewer, design-gap; sample config, T7 follow-up):
  an obsoleted review child blocks story `done` forever (no path adds a
  replacement review after planning). Orchestrator decision 2026-09-26:
  sample `done` gate ignores abandoned (obsolete/cancelled) reviews but
  still requires ≥1 passed review per review type. Config only; if the
  gate selector can't express "exclude class", flag the minimal Domain
  change.
- **F-58** (resolved, user, design-gap): M2 effect decisions 2026-09-26:
  (1) terminal states are left only via transitions whose sole role is
  `effect` (no agent/human reopens directly); (2) an effect targeting an
  item leased by another agent applies and releases that lease (as
  rollups do); the holder's next write fails clearly and it re-claims;
  (3) custom frontmatter fields deferred — M2 effects set built-in
  fields only (state via effect transitions, assignee, priority).
- **F-59** (resolved, user, scope-question): reporting + definition
  access, user 2026-09-26. Replaces deferred describe_position /
  workflow_summary / Mermaid export. Two read-only tools for every role:
  `workflow_state(item_id?, from?, to?)` — with item: type, state, stage,
  lease, assignee, permitted next moves + blockers, children's states,
  transition history (filtered by from/to); without item: counts per
  type/state, live/expired leases, transitions in range (throughput /
  cycle time). `get_workflow(type?, format: json|mermaid)` — loaded
  definition as structured data, or Mermaid state diagrams per type.
