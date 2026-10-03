# State-tree workflow model — scope

Not filed in the vault (no vault access). File under AGENTWF-US-001 when reachable; James assigns the ID. Commits need it.

## Problem

- Claim sets a lease and changes no state (`ClaimNext.cs:71`). Nothing can hang a command on it; the worktree is a hardcoded tool (`open_worktree`).
- Lease expiry is passive (`Lease.IsLive(now)`): no event, no transition, no hook, invisible on a dashboard. `derived` rules (`merging`/`ready-to-merge` by `lease: held/free`) fake states the model lacks.
- Authoring repeats across `states`, `transitions`, `stages`, `derived`, plus a park state and `answer` boilerplate per type. The abandon role list repeats in every type.
- Stage and transition both carry a role; the loader splits transitions and injects the stage's schema guard (`DefinitionMapper.Transitions`).
- `effects` (store writes, atomic) and `run` (external, before write) are undifferentiated; no post-write hook.
- `kind: park`, synthesized `ask`, `ask_decision`/`answer_decision` and the `Decision` record are special cases of a transition plus a work item. Decisions are long-lived records (ADR-level or requirement clarifications); an array inside the parent note neither persists nor links.
- Engine roles `rollup` and `effect` (`WorkflowRoles.cs`) and the derived `humanOnly` (`WorkflowPolicy.cs:191`) make "who is human" an engine concept. It should be configuration only.

## Decisions (made)

- Author workflows as a tree: **state → action → target state**. An action lists the `roles` that may take it (omitted means everyone) and may override its body per role with `as`. Claim and expiry are ordinary actions; a lease is a consequence of entering a claimed state.
- The tree is the only format. No flat `transitions:` escape hatch ((state, action) is unique; per-role differences are `as` overrides).
- Defined means allowed. No `can`, no `exits`.
- Action name = trigger. Rollup `advances`, history and callers use it.
- Role groups are named **role sets**.
- Reusable action bodies are **action templates** in a workflow-level `actions:` library, used by name.
- Roles are uniform. Nothing in code distinguishes a human from an agent; a human is a person filling a role. Engine vocabulary: `system`, `all`, `origin`, `lease`.
- A question to a decider is a **child `decision` work item**, not a record.
- Effects and rollups cascade under one planning model (see Cascade).
- Custom item fields are a separate scope (see Dependencies).

## Naming rule

- Collections are plural: `states`, `roles`, `role-sets`, `guards`, `effects`, `children`, `relations`.
- Single-valued keys are singular: `to`, `when`, `kind`, `lease`, `output`, `context`.
- Verb-form keys are third person: `requires`, `resolves`, `satisfies-dependencies`, `applies-to`.
- Named things are keys, not `name:` fields. Guards become keyed like states, roles and actions.
- Existing wart, left alone: gate `child`/`to` accept lists. Renaming breaks every workflow file.

## Grammar

```
workflow:    id, flag-type, finding-type, roles, role-sets, actions, types, children, rollups
roles:       list of declared role names (typos fail at load)
role-sets:   map of set name → list of roles
actions:     map of template name → action body (reusable)
type:        id-suffix, initial, file-scope, states, derived
states:      map of state → state body
state body:  kind, satisfies-dependencies, satisfies-siblings   (attributes)
             context, output                                    (defaults for the state's actions)
             as                                                 (map of role → {context, output}; per-role defaults)
             actions                                            (map of action → action body)
action body: roles, as, uses, to, when, guards, output, effects, before, after, lease, keep-lease
roles:       list of roles or role sets; omitted = everyone
as:          on an action: map of role → partial action body (any key except roles, as, uses)
             on a state: map of role → {context, output}
guards:      map of guard name → args (list = positional; map = named)
context:     sections, parent
```

Reserved, rejected as user names at load:
- State `all`: adds its actions to every non-terminal state. A duplicate action name in a state after expansion is a load error.
- Role `system`: the engine acting on a `when` condition (lease expiry, rollup, cascade). Replaces `rollup` and `effect`. Never part of `everyone`; name it in `roles` explicitly.
- Role set `everyone`: derived, every declared role except `system`. The default when an action has no `roles`.
- Role set `claimers`: derived, every role with a lease action. A user set named like a role, `everyone` or `claimers` is a load error.
- Target `origin`: the state before the current one, from history (today's `return-to-origin`).
- State-body keys `context`, `output`, `actions` and the attributes above; action-body keys above.

Action semantics:
- `lease: <duration>`: taking this action takes a lease for the actor; the target is a claimed state. A lease is required to act at a claimed state, never elsewhere (replaces the human-only exemption in `Submit`). `claim_next` finds candidates by lease actions.
- `keep-lease: true`: the actor must hold a live lease; the transition does not release it. Every other transition releases it (`Submit.cs:120`).
- `when: {lease: expired}` on a `system` action fires on lease lapse (existing `{lease: ...}` vocabulary). `when: {outcome: ...}` as today.
- `before`: external commands, run after effects are planned and before the write; failure rejects the action and nothing is written (today's `run`). `after`: run once the write is durable; failure cannot roll back, so it records a failed activity.
- `roles`: who may take the action. Entries are roles or role sets; omitted means `everyone`. Every entry must be declared.
- `as`: per-role override. On a state, `as` carries only `context` and `output`, and each key must name a role used by an action at that state (load error otherwise). The named role gets the action body with the override's keys replacing the base keys whole (no deep merge); other roles get the base. A key naming a role not in `roles` is a load error. Each overridden role compiles to its own transition.
- `output`: `{schema, sections, resolves, relations, children, activities, feedback}`. On an action it is that action's contract. On a state it is the default for the state's actions; an action's own `output` replaces it whole. `all`-injected actions never inherit it.
- `context.sections` / `context.parent`: what `get_context` shows (was `projection` / `parent-projection`). On a state it applies to every role there; `as.<role>.context` on the state customizes one role.
- Resolution for role R taking action A at state S, most specific first: `A.as[R]`, `A`, `S.as[R]`, `S`. Each level replaces the keys it sets whole. `get_context` with no action uses `S.as[R]` then `S`. `parent-states` becomes guard `parent-in` on the claim action, and runs in readiness.
- Hook entry: a catalog command name, or `{command: name, with: {input: template}}`. A command may declare `unless: {exists: "<path template>"}`; if the path exists the command is skipped and counts as success.
- A non-terminal state with no actions is a load error.

### Action templates

- `actions:` holds named action bodies. A use site with no body (`ask:`) uses the template of the same name; `uses: <template>` picks another. Overrides replace keys whole.
- A template body may carry `roles` (for example `ask` is for `claimers`). Override rule, same as the state-level `output` default: a key set at the use site replaces the template's key whole; unset keys are inherited. No deep merge.
- An unknown template name fails at load.
- Templates carry no identity. (state, action name) stays the unique key; a template only supplies the body.
- Separate from templates, the loader already can check that a rollup `trigger`/`advances` name resolves to a `system` action on the parent type, and fails at load when it does not.

### Guards

Keyed by name. The value is the args: a list is positional (today's guards), a map is named (new guards).

```yaml
guards:
  sections-present: [Description]
  parent-in: [in-progress]
  no-unresolved: [{decision: answered}]
```

- One guard per name per action. Duplicate keys are a YAML error.
- Order carries no meaning. No sample relies on list order today.
- The output schema guard is injected by the engine from `output.schema`; it is not a guard key.
- `GuardRef.Args` (string list) becomes a parsed node. `no-unresolved` needs structured args.

### Activities and resolving

Three separate concepts:

| Concept | What it is | Example |
|---|---|---|
| Action | A role moves an item between states | `answer` on a `decision` |
| Activity | A record on an item: kind, source ref, resolved flag | `decision.answered`, ref `D1` |
| Resolve | Marking activities resolved, in a submit's output | `resolves: [{decision: answered, cite: each}]` |

- **Activity kind** is `{item type: state reached}` authored as `{decision: answered}`, stored flat as `decision.answered`. Existing single-part kinds (`review-pass`) remain valid scalars. Kinds are free strings in config; the engine knows none.
- **Recording:** a new effect payload `record: <activity>` beside `set`. Same targets and bounds. The source item's id is stored as `ref`.
- **Citation** on an `output.resolves` entry (`cite`):
  - absent (default, today): one resolve marks every unresolved activity of that kind resolved (bulk).
  - `cite: each`: the submit must carry an engine-known field `resolved: [<ref>, ...]` naming every unresolved item of that kind; only those are marked; an omission is rejected.
  - A bare scalar entry means bulk.
- **Guard** `no-unresolved: [<kind>, ...]` blocks the action while any activity of those kinds is unresolved.
- Open: whether further citation modes are needed (for example auto-resolve on a state change).

### Effects

- Targets: `self | parent | children | siblings` (today) plus `related: <relation>` (new; for example `affects`).
- Payloads: `set: {field: value}` (today) and `record: <activity>` (new).
- Settable fields today: `status`, `assignee`, `priority` (`EffectPlanner.cs`). Data-driven fields come from the custom-fields scope.

### Cascade

- **Effects** are planned before any write (`EffectPlanner.Plan`): every effect and value is checked first; any failure changes nothing. Status effects run the target's transition with the `effect` role (`ApplyTransition`), which does **not** run that target's own effects. Result today: one level only. Grandchildren are not reached.
- **Rollup advances** run after the submit commits (`RollupCascade`), step by step, each a separate write, bounded by `CascadeGuard` (`MaxCascade`, default 8, per whole step). A refused step is skipped and reported as `unfired-rollup`; the submit still succeeds. Skipped step means the whole step, so a cascade over the limit moves nothing.
- **Required behavior (decided):** a cascade that cannot complete must fail the submit, not leave orphans. The model is a worklist run to a fixpoint, in memory, before any write:
  1. Apply one step: one transition and its effects on one item (in a plan, not the store).
  2. Each step enqueues follow-ups: targets whose own transition effects or rollup advances now fire.
  3. Repeat until the queue is empty, or the step limit is reached.
  4. Limit reached: refuse the whole submit, nothing written. The violation names the chain (`abandon T-1 → T-2 → T-3 … 50 steps`).
  - **No per-effect continue flag.** The existing visited-set (`CascadeGuard`: each item changes at most once per operation) already rules out loops, so the limit only bounds size. A child that should not cascade declares no effects on its transition.
  - **Relaxed rule:** `system`-role transitions may declare effects (today `EffectInvariants.cs:19-28` forbids it on `effect`-role transitions, as the loop guard). The visited-set replaces that guard.
  - **One limit, counted in steps** (item transitions), covering breadth and depth. A workflow setting, default higher than today's 8 (say 50).
  - Rollup advances are simulated in the plan as steps, not run after the commit. A step that is refused by a transition check refuses the submit.
  - **Dry run:** `submit` gains a dry-run option returning the planned steps (items, transitions, activities). The same planner serves the real submit.
  - **Cost:** the plan loads every item in the affected subgraph before any write, bounded by the limit.
  - **Caveat:** planning gives all-or-nothing on validation, not on I/O. Writes are token-checked PATCHes across files; the store has no transaction. A failure during writing (store down, token race) can leave a partial result. Writes are ordered and idempotent, so reconcile reports the gap and a re-run repairs it. State this in the docs; do not promise atomicity.
- Replaces the `rollup`/`effect` roles with `system`. The obsolete cascade is one effect in `all`:

```yaml
all:
  actions:
    abandon:
      to: obsolete
      effects:
        - target: children
          states:
            class: non-terminal
          set:
            status: obsolete
```

### Questions as work items

- `ask` (from `all`, by `claimers`, needs a live lease) creates a child `decision` and moves the parent to `awaiting-decision`, keeping the lease.
- A decider answers the decision. Its `answer` effect records `{decision: answered}` on the parent and on every `affects` target.
- The parent's `system` action `resume` fires (rollup advance on terminal decisions) `to: origin`, keeping the lease. The agent must resolve the `decision.answered` activities in its next submit (`resolves`, mode `each` by choice), enforced by the `no-unresolved` guard.
- If the lease lapsed while parked, reconcile treats a claimed state without a live lease as expired.
- A parent made obsolete cascades to its decision children, so the skipped case is only `affects` targets that are already terminal; those are skipped without error.
- **Scope.** A `decision` carries `scope`: `clarification` (parent-bound; the answer should reach the requirement) or `adr` (project-wide, parent optional, linked by the `affects` relation). New scopes need no change to general decision queries. `supersede` is a decider action to a terminal state and records `{decision: superseded}` on the `affects` targets.
- **Requirement update:** the answer is recorded on the decision; an unresolved `decision.answered` activity forces the work item's next submit to acknowledge it. Applying the answer to requirement text is the agent's job, enforced only by the acknowledgment.

### Roles and humans

- No `human` anywhere in code. `humanOnly` is removed; lease need is derived from claimed states.
- A decider role with no claim and no `ask` is an ordinary role. Who fills it (a person or an agent) is a token/persona matter, not engine logic.
- **Human override:** a user-only skill `/act-as <role> <action> <item>`, using an existing token or minting one on demand (`mint-token`). Frontmatter `disable-model-invocation: true` keeps the model from invoking it. Medium confidence on that flag; untested here.
- **The skill is a convenience, not a gate.** An agent can still call `submit` with a token it can read; the token is the real boundary (Phase 4 of per-call-identity declined a persona-file-read guard). Low risk accepted for now.

## Mapping to the Domain

| Authored | Domain |
|---|---|
| state map | `StateDefinition` |
| action at state | `TransitionDefinition(from, roles, trigger=action, to, when, guards, effects, runs)`; `roles` = expanded list |
| `as` override | a second `TransitionDefinition` for that role; the base keeps the remaining roles |
| `all` | expanded per non-terminal state |
| lease action target + state `context` | `StageDefinition` at the claimed state |
| `origin` | `TransitionTarget.ReturnToOrigin` |
| keyed guards | `GuardRef(name, args)` from the key |

Domain changes: claim as a transition; `output` moves from `StageDefinition` to `TransitionDefinition`; `after` hooks; `keep-lease`; `system` actor and lazy expiry in `Reconcile`; `record` effect and `related` target; activity kind as a structured pair; `resolves` modes; transitive, bounded, planned cascade; remove `StateKind.Park`, `StateClass.Park`, synthesized `ask`/`answer`, `WorkflowRoles.Rollup`/`Effect`, `humanOnly`, and the `Reconciliation.Decisions` parked-iff-pending check.

## Converted examples

Workflow header:

```yaml
roles: [business-analyst, architect, qa, spec-reviewer, dev, code-reviewer, security-reviewer, decider, approver]
actions:
  ask:
    roles: [claimers]
    to: awaiting-decision
    keep-lease: true
    output:
      children: [decision]
      sections:
        question: Question
        options: Options
  abandon:
    to: obsolete
    effects:
      - target: children
        states:
          class: non-terminal
        set:
          status: obsolete
children:
  - parent: "*"
    child: [flag, decision]
rollups:
  advances:
    - child: decision
      states:
        class: terminal
      parent: task
      trigger: resume
    - child: decision
      states:
        class: terminal
      parent: story
      trigger: resume
    - child: decision
      states:
        class: terminal
      parent: spike
      trigger: resume
```

`abandon` has no `roles`: everyone. `everyone` is derived, so the header declares no role set.

### decision

```yaml
decision:
  id-suffix: D
  initial: open
  states:
    all:
      actions:
        abandon:
    open:
      actions:
        answer:
          roles: [decider]
          to: answered
          output:
            sections:
              answer: Answer
          effects:
            - target: parent
              record:
                decision: answered
            - target: related
              relation: affects
              record:
                decision: answered
        supersede:
          roles: [decider]
          to: superseded
          output:
            sections:
              answer: Answer
            relations: [affects]
          effects:
            - target: related
              relation: affects
              record:
                decision: superseded
    answered:
      kind: terminal
      satisfies-dependencies: true
    superseded:
      kind: terminal
      satisfies-dependencies: true
    obsolete:
      kind: terminal
```

`scope` is set by the asker's `ask` output. Stored as a tag until custom fields land.

### task

```yaml
task:
  id-suffix: T
  file-scope: true
  initial: backlog
  states:
    all:
      actions:
        abandon:
        ask:
    awaiting-decision:
      actions:
        resume:
          roles: [system]
          to: origin
          keep-lease: true
    backlog:
      actions:
        claim:
          roles: [dev]
          to: in-dev
          lease: PT2H
          guards:
            parent-in: [in-progress]
          before: [open-worktree]
    in-dev:
      context:
        parent: [Technical Direction, Test Plan]
      actions:
        submit:
          roles: [dev]
          to: in-review
          guards:
            no-unresolved:
              - decision: answered
          output:
            schema: schemas/task-backlog.json
            resolves:
              - review-pass
              - decision: answered
                cite: each
            sections:
              commit: Commit
          before: [lint, run-tests]
        expire:                  # worktree stays: the next claimant reuses it
          roles: [system]
          to: backlog
          when:
            lease: expired
    in-review:
      actions:
        claim:
          roles: [code-reviewer]
          to: reviewing
          lease: PT1H
    reviewing:
      output:
        schema: schemas/task-in-review.json
        feedback: activity-records
      actions:
        approve:
          roles: [code-reviewer]
          to: done
          when:
            outcome: clean
          before:
            - command: merge-branch
              with:
                ref: "{branch}"
          after: [remove-worktree]
        request-changes:
          roles: [code-reviewer]
          to: backlog
          when:
            outcome: findings
        expire:
          roles: [system]
          to: in-review
          when:
            lease: expired
    done:
      kind: terminal
      satisfies-dependencies: true
      satisfies-siblings: true
    obsolete:
      kind: terminal
```

Catalog (a linked worktree always has `.git`; a stale empty directory does not):

```yaml
open-worktree:
  unless:
    exists: "{worktree}/.git"
  executable:
    name: git
    args: [-C, "{repo}", worktree, add, -b, "{branch}", "{worktree}"]
```

### spike

```yaml
spike:
  initial: backlog
  states:
    all:
      actions:
        abandon:
        ask:
    awaiting-decision:
      actions:
        resume:
          roles: [system]
          to: origin
          keep-lease: true
    backlog:
      actions:
        claim:
          roles: [architect]
          to: investigating
          lease: PT2H
    investigating:
      context:
        sections: [Description]
      actions:
        draft:
          roles: [architect]
          to: in-review
          guards:
            sections-present: [Description]
          output:
            schema: schemas/spike-backlog.json
            resolves: [review-pass]
            sections:
              answer: Answer
        expire:
          roles: [system]
          to: backlog
          when:
            lease: expired
    in-review:
      actions:
        claim:
          roles: [spec-reviewer]
          to: reviewing
          lease: PT1H
    reviewing:
      context:
        sections: [Description, Answer]
      output:
        schema: schemas/spec-review.json
        feedback: activity-records
      actions:
        approve:
          roles: [spec-reviewer]
          to: done
          when:
            outcome: clean
        request-changes:
          roles: [spec-reviewer]
          to: backlog
          when:
            outcome: findings
        expire:
          roles: [system]
          to: in-review
          when:
            lease: expired
    done:
      kind: terminal
      satisfies-dependencies: true
    obsolete:
      kind: terminal
```

### code-review (security-review is the same with its role)

```yaml
code-review:
  id-suffix: CR
  initial: pending
  states:
    all:
      actions:
        abandon:
    pending:
      actions:
        claim:
          roles: [code-reviewer]
          to: reviewing
          lease: PT1H
          guards:
            parent-in: [in-review]
    reviewing:
      context:
        parent: [Acceptance Criteria]
      output:
        schema: schemas/review-pending.json
        feedback: child-items
      actions:
        approve:
          roles: [code-reviewer]
          to: passed
          when:
            outcome: clean
        request-changes:
          roles: [code-reviewer]
          to: changes-requested
          when:
            outcome: findings
        expire:
          roles: [system]
          to: pending
          when:
            lease: expired
    changes-requested:
      actions:
        findings-resolved:       # fired by the rollup advance
          roles: [system]
          to: pending
    passed:
      kind: terminal
      satisfies-dependencies: true
    obsolete:
      kind: terminal
```

### story

```yaml
story:
  initial: backlog
  states:
    all:
      actions:
        abandon:
        ask:
    awaiting-decision:
      actions:
        resume:
          roles: [system]
          to: origin
          keep-lease: true

    backlog:
      actions:
        claim:
          roles: [business-analyst]
          to: defining
          lease: PT2H
    defining:
      actions:
        draft:
          roles: [business-analyst]
          to: definition-review
          output:
            schema: schemas/story-backlog.json
            resolves: [review-pass]
            sections:
              description: Description
              use-cases: Use Cases
              acceptance-criteria: Acceptance Criteria
        expire:
          roles: [system]
          to: backlog
          when:
            lease: expired
    definition-review:
      actions:
        claim:
          roles: [spec-reviewer]
          to: reviewing-definition
          lease: PT1H
    reviewing-definition:
      context:
        sections: [Description, Use Cases, Acceptance Criteria]
      output:
        schema: schemas/spec-review.json
        feedback: activity-records
      actions:
        approve:
          roles: [spec-reviewer]
          to: defined
          when:
            outcome: clean
        request-changes:
          roles: [spec-reviewer]
          to: backlog
          when:
            outcome: findings
        expire:
          roles: [system]
          to: definition-review
          when:
            lease: expired

    defined:
      actions:
        claim:
          roles: [architect]
          to: designing
          lease: PT2H
    designing:
      context:
        sections: [Description, Use Cases, Acceptance Criteria]
      actions:
        draft:
          roles: [architect]
          to: design-review
          guards:
            sections-present: [Description]
          output:
            schema: schemas/story-defined.json
            resolves: [review-pass]
            sections:
              technical-direction: Technical Direction
            relations: [depends-on, blocks]
            children: [task, code-review, security-review]
        expire:
          roles: [system]
          to: defined
          when:
            lease: expired
    design-review:
      actions:
        claim:
          roles: [spec-reviewer]
          to: reviewing-design
          lease: PT1H
    reviewing-design:
      context:
        sections: [Description, Use Cases, Acceptance Criteria, Technical Direction]
      as:
        security-reviewer:       # per-role default: security reads the design without the use cases
          context:
            sections: [Description, Technical Direction]
      output:
        schema: schemas/spec-review.json
        feedback: activity-records
      actions:
        approve:
          roles: [spec-reviewer, security-reviewer]
          to: architected
          when:
            outcome: clean
        request-changes:
          roles: [spec-reviewer, security-reviewer]
          to: defined
          when:
            outcome: findings
        expire:
          roles: [system]
          to: design-review
          when:
            lease: expired

    architected:
      actions:
        claim:
          roles: [qa]
          to: planning-tests
          lease: PT2H
    planning-tests:
      context:
        sections: [Use Cases, Acceptance Criteria, Technical Direction]
      actions:
        draft:
          roles: [qa]
          to: plan-review
          output:
            schema: schemas/story-architected.json
            resolves: [review-pass]
            sections:
              test-plan: Test Plan
        expire:
          roles: [system]
          to: architected
          when:
            lease: expired
    plan-review:
      actions:
        claim:
          roles: [spec-reviewer]
          to: reviewing-plan
          lease: PT1H
    reviewing-plan:
      context:
        sections: [Use Cases, Acceptance Criteria, Technical Direction, Test Plan]
      output:
        schema: schemas/spec-review.json
        feedback: activity-records
      actions:
        approve:
          roles: [spec-reviewer]
          to: test-planned
          when:
            outcome: clean
        request-changes:
          roles: [spec-reviewer]
          to: architected
          when:
            outcome: findings
        expire:
          roles: [system]
          to: plan-review
          when:
            lease: expired

    test-planned:
      actions:
        start:                   # no lease: a pure move
          roles: [dev]
          to: in-progress
    in-progress:
      actions:
        tasks-complete:          # rollup advance names this action
          roles: [system]
          to: in-review
    in-review:
      actions:
        approve:
          roles: [approver]
          to: merging
        close-no-change:         # research/docs: nothing to land
          roles: [approver]
          to: done
    merging:
      actions:
        claim:
          roles: [dev]
          to: landing
          lease: PT30M
    landing:
      actions:
        land:
          roles: [dev]
          to: done
          before:
            - command: push
              with:
                remote: origin
        expire:
          roles: [system]
          to: merging
          when:
            lease: expired

    done:
      kind: terminal
      satisfies-dependencies: true
    obsolete:
      kind: terminal
```

`as` override (hypothetical; no sample needs it yet): a senior developer skips review.

```yaml
    in-dev:
      actions:
        submit:
          roles: [dev, senior-dev]
          to: in-review
          before: [lint, run-tests]
          as:
            senior-dev:
              to: done
              before: [lint]
```

`finding` and `flag` convert the same way. `derived` blocks stay, minus the `lease: held/free` rules, which the claimed states replace.

## What changes

**Removed**
- `transitions:`, `stages:`, `kind: park`, per-type park and `answer` boilerplate
- `ask_decision`, `answer_decision`, `DecisionWrite`, `WorkItem.AskDecision/AnswerDecision/PendingDecision`, `Decision` record and the `decisions` note field (writes; see Migration)
- `Reconciliation.Decisions`
- `open_worktree`, `GitWorktreeGateway`, `OpenWorktree`, `WorktreeTools`, `ToolNames.OpenWorktree`, `IWorktreeGateway` (keep `WorktreeLayout`)
- `WorkflowRoles.Rollup`/`Effect`, `humanOnly`, stage-held output properties
- `lease: held/free` derived rules in samples; list-form guards (`{name, args}`)

**Added**
- Tree compiler in `DefinitionMapper`, new `workflow.schema.json` shape, `roles:` header, role sets, `all` expansion, keyed guards
- Domain: claim/expire transitions, `keep-lease`, `after`, `system`, expiry in `Reconcile`, per-transition output
- Effects: `record` payload, `related` target; activity kind pair; `resolves` modes; guard `no-unresolved`; guard `parent-in`
- Planned transitive cascade with dry-run and a workflow-level cascade limit
- Catalog `unless: {exists}`, commands `open-worktree`, `remove-worktree`
- `decision` type in samples; `/act-as` skill
- Diagram generator draws claimed states

**Unchanged**
- Layering, `Outcome<T>`/`Violation`, process neutrality (`system`, `origin`, `all`, `claimers`, `lease` are engine vocabulary), rollup `gates`/`advances`/`children`, catalog/allowlist rules, token identity

## Dependencies

- **Custom item fields** are a separate scope. `WorkItem`, `NoteKeys`, the mapper, renderer, patch plan, schema, queries and effect `set` all use fixed fields today (`ItemField`: status, assignee, priority, id, type, parent). Data-driven fields (a required minimum: id, owner, state, parent; the rest from config) would remove that. Until it lands, `scope` on a decision is a tag. Not checked: whether `query_work_items` filters by tag.

## Implementation plan

Principle: the old flat format keeps loading until one cutover. Slices S1-S3 and S8 are additive and ship alone on main; S4-S6 are the model change. Every slice: tests first, `dotnet build` (warnings are errors), `dotnet test`, architecture tests green, docs touched by the slice updated in the same PR. Each slice is a work item; James assigns IDs.

| Slice | Delivers | Main files | Depends | Size |
|---|---|---|---|---|
| S0 spikes | Answers to unverified claims (below); no product code | scratch | none | S |
| S1 activity model | Activity kind pair, `ref` on activities, `record` effect payload, `related` target, `resolves` modes + `resolved` submit field, guard `no-unresolved`, structured `GuardRef` args | `Domain/WorkItems/Activity`, `Workflows/OutputMap`, `EffectDefinition`, `Policy/EffectPlanner`, `EffectScope`, `Policy/*Guard`, `Infrastructure/Workflows` DTO+schema+mapper, `Obsidian` `NoteValues`/mapper, Application `Submit` input | none | L |
| S2 planned cascade | Worklist planner to a fixpoint, relaxed effect-role invariant, step limit as workflow setting, pre-commit advance simulation, dry-run on `submit` | `Policy/EffectPlanner`, `CascadeGuard`, `Application/Enforcement/Submitting/{Submit,RollupCascade,Effects}`, `EffectInvariants`, options binding | S1 (shares `EffectPlanner`; sequence, not parallel) | L |
| S3 idempotent commands | Catalog `unless: {exists}`, `open-worktree`/`remove-worktree` in `samples/commands.yaml` | `Application/Commands`, `Infrastructure/Commands`, `YamlCommandCatalog` | none | S |
| S4 domain core | Per-transition output, claim-as-transition (claimed states), `keep-lease`, `system` role replacing `rollup`/`effect`, lazy expiry in `Reconcile`, `after` hooks; removes park, `ask`/`answer`, `Decision`, `humanOnly` | `Domain/Workflows/*`, `Policy/*`, `Reconciliation`, `WorkItem`, Application `Submit`/`ClaimNext`/`Readiness`/`GetContext`/`GetWorkflowState` | S1, S2 | XL |
| S5 tree loader | Tree DTOs, compiler (`all`, role sets, templates, keyed guards), `roles:` check, reserved-name and dead-end checks, new schema, compiled-form printer | `Infrastructure/Workflows/*`, `workflow.schema.json`, `get_workflow`, `get_workflow_diagram` | S4 types (can start against the S4 interfaces) | L |
| S6 conversion | All samples to the tree incl. `decision`; loader and sample tests rewritten; docs and `.agents/*`; worktree tool, tests and docs removed; diagram shows claimed states | `samples/`, `tests/`, `docs/`, `.agents/`, `Mcp/Tools/Worktrees`, `RoleTools`, `ToolNames` | S3, S4, S5 | L |
| S7 migration | One-time command (option B), dry-run default, idempotent; cutover audit (leases, removed state names) | `Mcp/Cli` | S6; vault count | M |
| S8 `/act-as` | User-only skill, existing or on-demand token | `.claude/skills/` | none (needs only `mint-token`) | S |
| S9 (optional) | `claim:` shorthand generating the claim/expire pair | loader | S6 | S |

Custom item fields: separate scope, not scheduled here.

### Order and parallelism

- S0 first. S1 → S2 in sequence (both change `EffectPlanner`). S3 and S8 in parallel with them (separate worktrees, no shared files).
- S4 → S5 → S6 after S2. S5 can begin once S4's domain types are fixed.
- S7 last; it gates the cutover.
- **Merge strategy for S4-S6 (open decision 8).** Either (a) one integration branch, with commits green individually, merged after S6; or (b) S4 merges alone with a temporary adapter in the old loader that synthesizes claim transitions from stages, deleted in S6. (a) is cheaper if S4-S6 take days; (b) keeps main shippable at the cost of throwaway code. Lean (a).

### Tests first, per slice

Integration tests launch the real `AgentWorkflow.Mcp` as a child process over stdio (`Integration/Pipeline`, `RealServer`), with a loopback HTTP listener serving `FakeVault`; unit tests below may still use `FakeVault` in process.

- **S1:** activity round-trips through the note (kind pair, `ref`, resolved) — `NoteValues`/mapper tests; `record` writes onto parent and related targets; `resolves` mode `each` rejects a missing ref and marks only named refs; `no-unresolved` blocks; old single-part kinds still load.
- **S2:** table of cascade shapes (chain, fan-out, diamond, loop) against the planner — loop terminates via the visited-set; limit breach refuses with the chain in the message and writes nothing (`FakeVault` asserts no PATCH); dry-run returns steps without writing; advance simulated pre-commit; grandchild abandon cascades.
- **S3 (done):** `unless.exists` skips and reports success (no record); missing path runs; catalog schema rejects a bad `unless`.
- **S4:** claim sets lease and moves state; expiry transition fires on read of an expired claimed state; `keep-lease` keeps it and other transitions release; a claimed state without a live lease reconciles as expired; per-transition output validated; park-era tests deleted with the code.
- **S5:** each reserved-name and dead-end error; `all` expansion collision; role-set vs role name clash; template override and unknown template; keyed-guard duplicate; compiled form equals the expected (state, role, action, target) rows for each sample.
- **S6:** sample workflows load and run the `decision` flow end to end (ask, answer, resume, resolve); worktree opens on claim via the catalog command; obsolete cascade reaches grandchildren.
- Architecture tests unchanged; add one: Domain/Application name no sample role (`decider`, `approver`, `human`) or state.

### Spikes (S0; answers change the plan)

1. Pre-commit advance simulation: read `ItemContextLoader`, `Readiness`, `Rollups`, `GuardContext` and confirm advances can run over in-memory planned items. If not, S2 grows. Reading only.
2. Does `query_work_items` filter by tag (interim `scope` storage). Resolved from code: `TagContains` translates to JsonLogic `in` over `frontmatter.tags`; not yet run against the live vault.
3. Does skill frontmatter `disable-model-invocation` do what the doc assumes.
4. Vault count of `decisions` entries (needs the vault; decides S7's size).
5. Can the old sample `kanban.commands.workflow.yaml` be converted by script (a one-off converter) instead of by hand; saves S6 time and doubles as a test oracle.

### Gates needing James

- Work item IDs per slice (vault unreachable).
- Open decisions 2, 3, 11.
- Commit of the earlier uncommitted work (personas, worktree tool, derived status, spike path, command catalog) before S1 starts, so slices have a clean base.

## Migration (options; not decided)

Reconcile enforces "parked iff pending decision" (`Reconciliation.cs:70-82`), so a half-migrated item is reported unreachable. Two kinds of data break: `decisions` records (including pending ones on parked items) and leases/states in removed names (the old park state).

Decisions are long-lived records, so dropping them is out.

| | How | Pro | Con |
|---|---|---|---|
| A. Drain, then ignore | Answer every pending decision before cutover; leave the old field inert | No code | Old answers stay in arrays: unsearchable, unlinkable. Loses history |
| B. One-time command | CLI like `mint-token`: per note with `decisions`, create a child `decision` per entry (answered or open), move a parked parent to `awaiting-decision`, remove the field. Dry-run by default, idempotent | Full fidelity; in-flight questions survive | New tool; needs vault access; writes many notes |
| C. Dual-read, write new | Old read tooling stays, new asks write only the new shape | No vault writes | Two shapes of one fact; old park state stays defined; pending legacy decisions need the old answer tool; temporary code everywhere |
| D. Keep old tools until drained | Retain ask/answer and `Decision` until cutover | Safe rollout | Two systems in parallel |

Recommendation: B. Release all leases and audit states before cutover (read-only check). Vault count of `decisions` entries would confirm the cost; not available this session.

## Open decisions

1. **Migration option.** Resolved: B as a filter-driven normalizer (T7). Dry-run, inspect, adjust filter, then real run; rollback is a vault git snapshot.
2. **Expiry clock.** Lazy on next touch (lean) plus an optional external poller that calls reconcile.
3. **Abandon from a claimed state needs cleanup.** `all → abandon` cannot carry `remove-worktree` for `in-dev` only. Repeat the action in `in-dev`, or add a state-level `on-leave` hook. Add `on-leave` only if repetition proves real.
4. **Nesting form.** Resolved: state → `actions` → action, with `roles` (default everyone) and `as` overrides; state attributes stay flat beside `context`, `output`, `actions`. Loader-only; the Domain keeps `TransitionDefinition(roles)`, so the shape can change later.
5. **Resolve citation.** Resolved: `cite: each` on a `resolves` entry means the submit must name every open record by ref; absent = one resolve clears all open records of that kind (bulk). Replaces `mode: all|each`.
6. **Cascade limit default** (say 50); setting lives in the workflow file.
7. **Interim `scope` storage.** Resolved: tag (e.g. `scope-story`) until custom item fields land; custom field preferred long term. T0 verifies tag filtering.
8. **S4-S6 merge strategy.** Resolved: integration branch; T4-T6 merge to `main` together once green.
9. **Template use.** Resolved: no body = same-name template; `uses:` names another. No `~`.

## Risks (medium confidence unless stated)

- Test rewrite is large. Loader and sample tests certainly change; Domain tests likely build flat definitions directly and mostly survive (not verified).
- A claimed state without a live lease is the new invalid shape (for example `resume` after lapse). Reconcile must treat it as expired.
- Readiness and `CandidateScan` move from "stage at state for role" to "lease actions for role"; `parent-in` must run in readiness.
- `StageAt(item.State)` lookups in `Submit`, `GetContext`, `GetWorkflowState`, `Readiness` change meaning.
- Planned transitive cascade is the largest new piece: simulating advances over planned states extends `PlannedGates`, which only looks one level. Not verified to be cheap.
- Plan-first does not make multi-note writes atomic; partial failure on I/O remains, repaired by reconcile.
- `resolves` with `each` needs an engine-known submit field, which changes the submit input shape.
- T0 findings (code reading; no run against the live vault):
  - Pre-commit advance simulation is feasible, S2 does not grow. Policy is sync over `ItemContext`; `Effects.PlanAsync` already builds an in-memory parent context with `children: [ctx.Item, ..siblings]`. Needs a planned-items overlay reader (like `TokenLedger`), and the planned parent must carry the op's transition so `CommittedChildren` (`IsCommitted`) counts new children.
  - `no-unresolved` in readiness is feasible: `EvaluateAdvance` already evaluates guards over `StageOutput.Empty` with `checkLease: false`. Readiness must build a `GuardContext` for the claim transition the same way (today `Readiness.Check` takes no transition).
  - `resume` on an `awaiting-decision` parent: an advance rule plus `ReturnToOrigin` target already exist (the park exit). It fires only when every child of the rule's type is in the selector, so a parent with several open decisions resumes after the last one is answered. Not run; medium confidence.
  - `record`/`related` writes do not change state, so `CascadeGuard.Admit` (counts moved items only) does not count them; decide in S1 whether target writes count toward `MaxCascade`.
  - `disable-model-invocation: true` makes a skill user-slash-only: the model cannot call it via the Skill tool and it is hidden from the model's listing (high confidence, code.claude.com/docs/en/skills). Fits the `/act-as` skill.
  - Subagent `tools:`/`disallowedTools:` restrict MCP tools, with server patterns `mcp__server`, `mcp__server__*` (high confidence, docs/en/sub-agents). Subagents do not inherit skills; `skills:` preloads only skills without `disable-model-invocation`. A single skill cannot be blocked while the Skill tool is allowed; omit `Skill` from `tools:` to block all.
- All existing workflow files break at once. Convert all samples in one phase and ship the compiled-form printer with the loader.
- `after` failure semantics (recorded, best-effort) need their own tests.
- Late-firing lazy expiry hooks can surprise; document it.
10. **Per-role `context`.** Resolved: state-level `as: {<role>: {context, output}}` (see Grammar).
11. **`roles` as a list filter.** State level is keyed (name → body); `roles` is a list. A keyed form (`roles: {dev: ~}`) is possible if the list reads inconsistent. Loader-only.
