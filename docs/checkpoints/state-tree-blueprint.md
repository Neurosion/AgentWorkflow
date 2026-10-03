# State tree: structural blueprint

Companion to `state-tree-scope.md`. Shell only: types, responsibility, method contracts. Slice tags (S1–S8) match the scope doc's implementation plan.
Legend: **NEW**, **CHANGED**, **REMOVED**, unmarked = unchanged.

## 1. ER diagram: definition model (Domain, immutable, loaded from YAML)

```mermaid
erDiagram
    WorkflowDefinition ||--o{ ItemTypeDefinition : types
    WorkflowDefinition ||--o{ RoleSet : "role-sets (NEW S5)"
    WorkflowDefinition ||--o{ ChildRule : children
    WorkflowDefinition ||--o{ GateRule : gates
    WorkflowDefinition ||--o{ AdvanceRule : rollups
    WorkflowDefinition ||--o| CascadeSettings : "limits (NEW S2)"
    ItemTypeDefinition ||--|{ StateDefinition : states
    ItemTypeDefinition ||--o{ DerivedStateRule : derived
    StateDefinition ||--o{ TransitionDefinition : "actions out of state"
    TransitionDefinition }o--|{ RoleName : roles
    TransitionDefinition ||--o| OutputMap : "output (moved from Stage, S4)"
    TransitionDefinition ||--o| LeaseSpec : "lease / keep-lease (NEW S4)"
    TransitionDefinition ||--o{ GuardRef : guards
    TransitionDefinition ||--o{ EffectDefinition : effects
    TransitionDefinition ||--o{ HookRef : "before / after (NEW S4)"
    TransitionDefinition ||--o| TransitionTarget : to
    TransitionDefinition ||--o| OutputMatch : when
    StateDefinition ||--o| ContextSpec : "state context (NEW S4, was Stage.Projection)"
    OutputMap ||--o{ ActivityKind : activities
    OutputMap ||--o{ ResolveRule : "resolves (CHANGED S1)"
    OutputMap ||--o{ RelationKind : relations
    OutputMap ||--o{ ItemTypeName : children
    EffectDefinition ||--|| EffectTarget : target
    EffectDefinition ||--o| SetPayload : set
    EffectDefinition ||--o| RecordPayload : "record (NEW S1)"
    EffectTarget }o--|| RelationTarget : "related (NEW S1)"
    ResolveRule ||--|| ResolveMode : "all | each"
    ActivityKind ||--|| ItemTypeName : "item type"
    ActivityKind ||--|| StateName : "state reached"
```

Removed from this graph: `StageDefinition` (folded into state/transition/`ContextSpec`/`LeaseSpec`), `StateKind.Park`, `ReviewSettings` (re-expressed as actions, see §4).

## 2. ER diagram: runtime model (per item, stored in the vault)

```mermaid
erDiagram
    WorkItem ||--o{ Activity : activities
    WorkItem ||--o{ TransitionRecord : transitions
    WorkItem ||--o{ Relation : relations
    WorkItem ||--o| Lease : lease
    WorkItem }o--o| WorkItem : parent
    WorkItem ||--o{ Decision : "REMOVED S4 (decision becomes a child WorkItem)"
    Activity ||--|| ActivityKind : kind
    Activity ||--|| ActivityRef : "ref (NEW S1)"
    Activity ||--o| DateTimeOffset : resolvedAt
    Activity ||--o{ FindingRecord : findings
    TransitionRecord ||--|| ActionName : "action (was trigger)"
    TransitionRecord ||--o| WorkItemId : cause
    CascadePlan ||--|{ CascadeStep : steps
    CascadeStep ||--|| WorkItem : "item after step (in memory)"
    CascadeStep ||--o| CascadeStep : "caused by"
    SubmitPlan ||--|| CascadePlan : "(NEW S2) writes derive from"
```

## 3. Domain: new and changed types

### 3.1 Workflow definition (`Domain/Workflows`)

| Type | Slice | Responsibility | Members / behavior |
|---|---|---|---|
| `ActivityKind` | S1 CHANGED | Identity of an activity: `{item type, state reached}`. | `ActivityKind(ItemTypeName? type, StateName state)`; `Parse("decision.answered")` splits on first `.`, single-part stays valid (type null); `ToString()` flat form for storage; equality by both parts. |
| `ActivityRef` | S1 NEW | Stable pointer from an activity to what it concerns (e.g. decision item id). | `WorkItemId? Item`, `string? Key`; `Parse/ToString`. Used by `resolved: [refs]` matching. |
| `ResolveRule` | S1 NEW | One entry of `output.resolves`: kind + mode. | `ActivityKind Kind`, `ResolveMode Mode`. Replaces bare `IReadOnlyList<ActivityKind> Resolves` on `OutputMap`. |
| `ResolveMode` | S1 NEW | Closed set `All`, `Each`. | `All`: submit resolves every unresolved activity of kind. `Each`: submit must carry `resolved: [ref]` covering all unresolved of kind. |
| `RecordPayload` | S1 NEW | Effect payload writing an activity onto the target. | `ActivityKind Kind`, `ActivityOutcome Outcome`, `string? NoteTemplate`; templates resolve against `EffectScope`. |
| `EffectDefinition` | S1 CHANGED | Adds `Record` beside `Set`; exactly one of the two. | `EffectDefinition(Target, Types, States, Set?, Record?)`; ctor rejects both/neither. |
| `EffectTarget` | S1 CHANGED | Adds `Related(RelationKind)` to `Self | Children | Siblings | Parent`. | Convert enum to closed record hierarchy so `Related` can carry the relation. |
| `GuardRef` | S1 CHANGED | Guard name + parsed args. | `GuardRef(string name, GuardArgs args)`; `GuardArgs` = `Positional(IReadOnlyList<string>)` or `Named(IReadOnlyDictionary<string,string>)`. Old `IReadOnlyList<string>` ctor kept as overload until S5. |
| `TransitionDefinition` | S4 CHANGED | One **action**: a state-scoped, role-gated move. | Rename `Trigger`→`Action` (`ActionName`). Add `OutputMap Output`, `LeaseSpec? Lease`, `IReadOnlyList<HookRef> Before`, `After`. `Runs`→`Before`. `IsEffectInto/IsEffectOnly`→`IsSystem`. Drop `ReturnToOrigin` special-casing: `origin` stays as `TransitionTarget.Origin`, used by `resume`. |
| `LeaseSpec` | S4 NEW | Claim semantics of an action. | `TimeSpan? Duration` (set = claim action, target is a claimed state), `bool Keep` (`keep-lease`). `IsClaim => Duration is not null`. |
| `HookRef` | S4 NEW (was `RunRef`) | A catalog command run `before` (pre-write, failure refuses) or `after` (post-write, best-effort). | `Command`, `With`, `Records?`, `HookPhase Phase`. |
| `StateDefinition` | S4 CHANGED | State + its `ContextSpec` (any acting role) and default `OutputMap`; `Claimed` derived. | `ContextSpec? Context`, `OutputMap? DefaultOutput` (applied to actions lacking their own, never to `all`-injected ones), `IReadOnlyDictionary<RoleName, StateRoleDefaults> As` (per-role `Context`/`Output`); `ContextFor(role)` and `OutputFor(role, action)` apply the resolution order `A.as[R]`, `A`, `S.as[R]`, `S`; `bool IsClaimed(ItemTypeDefinition)` true iff reached by a claim action. |
| `ContextSpec` | S4 NEW | What an acting role sees at a state (was `Stage.Projection`/`ParentProjection`/`ParentStates`). | `IReadOnlyList<SectionName> Sections`, `IReadOnlyList<SectionName> ParentSections`. |
| `ItemTypeDefinition` | S4 CHANGED | Drops `Stages` and `Park`. | `ActionsFrom(StateName)`, `ClaimActionsFor(RoleName)`, `IsAssignable(role)` = has a claim action. `ClaimedStates` derived. |
| `WorkflowRoles` | S4 CHANGED | `Rollup`+`Effect` → `System`. Add `All` (state wildcard), `Everyone` and `Claimers` (derived role sets; `Everyone` excludes `System`), `Origin`. | `Reserved`: `System`, `Everyone`, `Claimers`. Engine vocabulary, no sample names. |
| `RoleSet` | S5 NEW | Named group of roles, expandable anywhere `roles` is accepted. | `Name`, `IReadOnlyList<RoleName> Members`; `Expand(IEnumerable<string>)`. |
| `CascadeSettings` | S2 NEW | Workflow-level limits. | `int MaxSteps` (default 50). Replaces `RollupOptions.MaxCascade`. |
| `WorkflowDefinition` | S4/S5 CHANGED | Drops `SynthesizeAsk`/`Load` park logic; carries `RoleSets`, `Cascade`. `AgentRoles` property removed (no human/agent split). | `Create(...)` gains `roleSets`, `CascadeSettings`; invariant checks: duplicate (state, action) after `all` expansion, `as` key naming a role not in `roles`, set named like a role, lease action whose target isn't claimed, `keep-lease` on non-claimed origin, `system` action declaring `lease`. |

### 3.2 Policy (`Domain/Policy`)

| Type | Slice | Responsibility | Methods |
|---|---|---|---|
| `IGuard` | S1 | Unchanged shape. Args come from `GuardContext.Transition` typed node. | `Check(GuardContext)`. |
| `NoUnresolvedGuard` | S1 NEW | Blocks while activities of given kinds are unresolved. | `Check`: filter `Item.Activities` by kind where `!IsResolved`; one violation per kind with count + refs. `ReadsOutput=false` so readiness can judge it. |
| `RelatedGuard` | S1 NEW | Generic type+action relation guard (from keyed-guard discussion). | `Check`: for relation kind `R` assert every target matches `{type, state}` selector. |
| `OutputApplier` | S1 CHANGED | Applies output to item. `Resolves` handling branches on mode. | `ResolveActivities(item, rules, output)`: `All` = current behavior (`OutputApplier.cs:76`); `Each` = read `resolved: [refs]` from output, resolve those, violation for every unresolved ref not supplied or unknown ref supplied. `KnownKeys` adds `resolved` when any rule is `Each`. |
| `EffectPlanner` | S1/S2 CHANGED | Turns fired effects into planned writes; now pure step function for the cascade. | `PlanStep(def, step, scope, now): Outcome<StepResult>` where `StepResult(IReadOnlyList<WorkItem> Changed, IReadOnlyList<CascadeStep> FollowUps)`. Handles `Set` (status/assignee/priority) and `Record` (append activity with `Cause`). `Related` resolves via `EffectScope.Resolve`. No longer calls `ApplyTransition` bypass: status sets go through `WorkflowPolicy.EvaluateSystem` and enqueue a `CascadeStep` so target's own effects fire. |
| `CascadeStep` | S2 NEW | One pending transition in the worklist. | `WorkItem Item`, `ActionName Action`, `RoleName Role` (always `system` after step 0), `WorkItemId? Cause`, `int Depth`. |
| `CascadePlan` | S2 NEW | Result of running the worklist to fixpoint, all in memory. | `IReadOnlyList<CascadeStep> Steps`, `IReadOnlyDictionary<WorkItemId, WorkItem> Final`, `IReadOnlyList<ChildDraft> NewChildren`. `WriteOrder()` = new children, updated, effect targets, root item last (today's `SubmitPlan` ordering). |
| `CascadePlanner` | S2 NEW (replaces `CascadeGuard` + most of `RollupCascade`) | Runs the worklist. | `Plan(def, rootStep, loader, now): Outcome<CascadePlan>`: dequeue → `policy.Evaluate*` → `EffectPlanner.PlanStep` → enqueue follow-ups (effect-driven transitions, then `policy.EvaluateAdvance` on each changed parent). Visited set on `(item, from, action)` prevents cycles. Exceeds `MaxSteps` → `Outcome.Fail` with violation `CascadeLimit` naming the chain. All-or-nothing: any refused step fails the whole plan (today's skip-and-report `unfired-rollup` goes away for planned steps). |
| `WorkflowPolicy` | S4 CHANGED | Central rules. | `PermittedActions(def, ctx, actor, now)` (was `PermittedTriggers`); `Evaluate(...)` unchanged signature; add `EvaluateSystem(def, ctx, action, now)` replacing `EvaluateEffect`; `EvaluateAdvance` returns `ActionName?` for the `system` role; `CheckLease(item, transition, actor, now)`: lease required iff item's state is claimed and action isn't `system`; `ExpiryAction(def, ctx, now)`: finds `system` action with `when: {lease: expired}`. Drop `humanOnly` (`WorkflowPolicy.cs:191`). |
| `LeaseRules` | S4 CHANGED | Lease checks. | Add `IsExpired(Lease, now)`; `Check` stays for claimed-state actors; release handled by `LeaseSpec.Keep` (see Submit). |
| `Reconciliation` | S4 CHANGED | Drift repair. | Drop `Decisions` check (`:70-82`); add: item in claimed state with no/expired lease → propose `system` expiry action; unresolved decision children with no `awaiting-decision` parent → report. |
| `Readiness` | S1 CHANGED | `list_ready_work`/`CheckReadiness`. | Evaluate `ReadsOutput=false` guards incl. `no-unresolved`. |

### 3.3 Work items (`Domain/WorkItems`)

| Type | Slice | Change |
|---|---|---|
| `WorkItem` | S4 | Remove `Decisions`, `PendingDecision`, `AskDecision`, `AnswerDecision`. `Claim(Lease)` stays (called by the claim-action path). `ApplyTransition(to, role, actor, now, op, cause)` unchanged; `role` may be `system`. Add `Tags` mutation for interim decision `scope` (S4, open decision 7). |
| `Activity` | S1 | Add `ActivityRef? Ref`. `Kind` becomes the two-part `ActivityKind`. |
| `TransitionRecord` | S4 | `Trigger`→`Action` name in stored record (migration S7 maps old key). |
| `Decision` | S4 REMOVED | Replaced by a `decision` item type in the workflow YAML. Zero Domain code names it. |

## 4. Infrastructure: loader (S5) and adapters

| Type | Slice | Responsibility | Methods |
|---|---|---|---|
| `TreeDocument` (DTO) | S5 NEW | Raw YAML shape: `id, flag-type, finding-type, roles, role-sets, actions, types, children, rollups`; state body `kind, satisfies-*, context, output, actions`; action body `roles, as, uses, to, when, guards, output, effects, before, after, lease, keep-lease`. | Plain records, mapped by `YamlDotNet`; no logic. |
| `TreeSchema` | S5 NEW | JSON schema for the tree grammar. | Supersedes `workflow.schema.json`; keep old one for the legacy reader until S7 migration completes. |
| `TreeCompiler` | S5 NEW | Orchestrates compile: DTO → `WorkflowDefinition`. | `Compile(TreeDocument, CommandCatalog): Outcome<WorkflowDefinition>`; runs the passes below in order, collects all violations with YAML paths. |
| `RoleSetExpander` | S5 NEW | Replaces set names with members; computes derived `claimers` and `everyone`; an action with no `roles` gets `everyone`. | `Expand(roles, sets, claimActionsByRole)`; error on set/role name clash or undeclared role. |
| `AllExpander` | S5 NEW | Expands state `all` to each non-terminal state. | `Expand(type)`; error on duplicate action name in a state after expansion. |
| `RoleOverrideExpander` | S5 NEW | Applies `as:` overrides. | `Expand(action)`: base transition keeps the remaining roles; each overridden role gets its own transition with override keys replacing base keys whole; error on `as` key not in `roles`. |
| `ActionTemplates` | S5 NEW | Header `actions:` library; `ask:` with no body = same-name use, `uses: <name>` explicit. | `Resolve(site, library)`; override = replace key whole; no identity carried by template. |
| `KeyedGuardParser` | S1/S5 NEW | Parses `guards:` map (name → list = positional, map = named). | `Parse(YamlMappingNode): IReadOnlyList<GuardRef>`; injects engine schema guard from `output.schema`. |
| `GuardResolver` | S1 CHANGED | `GuardRef` → `IGuard`. | Switch gains `no-unresolved`, `related`; args consumed via `GuardArgs`. |
| `ActivityKindParser` | S1 NEW | `{decision: answered}` ↔ `decision.answered`. | `FromYaml(node)`, legacy single-part accepted. |
| `DefinitionMapper` | S5 CHANGED | Maps compiled tree to Domain; no more per-stage owner splitting. | Shrinks to thin mapper. |
| `CompiledFormPrinter` | S5 NEW | Prints fully-expanded tree (all/sets/templates resolved) for review. | `Print(WorkflowDefinition): string`; exposed by a CLI verb, used in tests as golden output. |
| `YamlCommandCatalog` | S3 CHANGED | `unless: {exists: "{worktree}/.git"}` precondition on a command. | `Spec.Preconditions`; evaluated pre-spawn, skip = success no-op. Add `open-worktree`, `remove-worktree` commands to `samples/commands.yaml`. |
| `NoteValues` | S4 CHANGED | Serialize activity `ref`; drop `Decisions(...)`. | |
| `LegacyWorkflowMigrator` | S7 NEW | Option B: converts old stage/trigger YAML and stored items to tree form. | `Migrate(workflowPath): Outcome<string>` (YAML text), `MigrateItem(note)`: `Decisions` → child decision items, triggers → actions, park state → `awaiting-decision`. Dry-run default. |

## 5. Application (S2, S4)

| Type | Slice | Responsibility | Methods |
|---|---|---|---|
| `Submit` | S2/S4 CHANGED | The one transition entry point for agent actions. | `Execute(request)`: load → authenticate role → `policy.Evaluate` → `policy.CheckLease` → `OutputApplier` → `before` hooks → `CascadePlanner.Plan` → commit writes in `WriteOrder()` → `after` hooks (best-effort, failure recorded as activity). `DryRun` flag: stops after plan, returns the `CascadePlan` rendered. Lease: release on any transition unless `LeaseSpec.Keep` (was `Submit.cs:120`). |
| `ClaimNext` | S4 CHANGED | Claim = run a claim action. | `Execute(role)`: pick ready item with a claim action for role → delegates to `Submit` with that action; no separate lease code. |
| `ExpireLeases` | S4 NEW | Lazy and optional-poller expiry. | `Touch(item, now)` called by every read/write path on an item in a claimed state: if `policy.ExpiryAction` fires → run via `CascadePlanner` as `system`. `Sweep(now)` for optional poller. |
| `RollupCascade` | S2 REMOVED | Logic moves into `CascadePlanner` (advances simulated pre-commit). | |
| `GetContext` / `GetDerivedState` / `Views` | S4 CHANGED | Read role's `ContextSpec` at current state; expose `PermittedActions`, unresolved activities, pending decision children. | |
| `ToolNames` / `RoleTools` | S4 CHANGED | Drop park/decision/worktree tools; `act` verbs keyed by action name. | |

## 6. Mcp (S3, S8)

| Item | Slice | Responsibility |
|---|---|---|
| `Composition/` | S2, S4 | Register `CascadePlanner`, `ExpireLeases`, `TreeCompiler`; nothing else in Mcp references Infrastructure. |
| `/act-as` skill | S8 NEW | User-only (`disable-model-invocation: true`, untested). `/act-as <role> <action> <item>`: reuse an existing token or mint via `mint-token`, then call the same tool the agent would. Convenience, not a gate. |
| `mint-token` CLI | S8 CHANGED | Mint for any declared role on demand. |
| `migrate` CLI verb | S7 | Wraps `LegacyWorkflowMigrator`. |

## 7. Slice to type map

| Slice | Adds / changes |
|---|---|
| S0 | spikes only: pre-commit advance simulation; `no-unresolved` in readiness; `resume` on `awaiting-decision` parent |
| S1 | `ActivityKind`, `ActivityRef`, `ResolveRule`/`ResolveMode`, `RecordPayload`, `EffectTarget.Related`, `GuardArgs`, `NoUnresolvedGuard`, `RelatedGuard`, `KeyedGuardParser`, `OutputApplier` modes |
| S2 | `CascadeStep`, `CascadePlan`, `CascadePlanner`, `CascadeSettings`, `Submit` dry-run, remove `RollupCascade`/`CascadeGuard` |
| S3 | catalog `unless.exists`, worktree commands |
| S4 | `LeaseSpec`, `HookRef`, `ContextSpec`, `System` role, per-transition `OutputMap`, lazy expiry, `after`; remove park, `Decision`, `StageDefinition`, `humanOnly` |
| S5 | tree loader: `TreeDocument`, `TreeCompiler`, expanders, templates, printer |
| S6 | samples, tests, docs converted; worktree tools removed |
| S7 | `LegacyWorkflowMigrator` |
| S8 | `/act-as` |

## 8. Test seams (tests-first per slice)

- `CascadePlanner`: pure, Domain-level; fake loader returns in-memory items. Cases: chain within limit, limit breach names chain, cycle refused, refused step fails whole plan.
- `OutputApplier`: `All` vs `Each` (missing ref, unknown ref, partial).
- `TreeCompiler`: golden compiled-form per sample; load errors for duplicate-after-`all`, set/role clash, `as` on an unlisted role, omitted `roles` = everyone, lease on non-claimed target.
- `WorkflowPolicy.CheckLease`: claimed vs unclaimed state, `keep-lease`, expired, `system` exempt.
- Architecture tests: no sample names in Domain/Application (`system`, `origin`, `all`, `claimers`, `lease` allowed).

## 9. Caveats

- Shapes are design-level; exact ctor signatures settle during the slice. Medium confidence on `EffectTarget` as record hierarchy (enum is used at `EffectScope.Resolve`; check call sites in S1).
- `OutputApplier.cs` is 445 lines; `Each` mode likely wants extraction into its own type, not more lines there.
- Pre-commit advance simulation (S0.1) is unverified; `CascadePlanner` depends on it.
- Not atomic on I/O: `WriteOrder()` with root item last is the commit marker; `Reconciliation` repairs partial writes.
