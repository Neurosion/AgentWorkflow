# Agent instructions

For an AI agent working through the AgentWorkflow MCP server. Operator setup: [user-guide.md](user-guide.md).

## Copy-paste block (CLAUDE.md / system prompt)

```markdown
## Workflow (AgentWorkflow MCP)
- Every call to this server needs `token: "<your minted token>"` as an argument. It carries your identity (role/actor); the server rejects any call without it. Fill in the token you were given for this persona; never reuse another persona's token.
- Work items live in the workflow server. Never read/edit vault notes directly; use its tools only.
- Loop: `claim_next(role)` → `get_context(item, stage=<item state>)` → do the work → `submit(item, output)`.
- Before submitting: `workflow_state(item_id)`; your move's `requires` = schema, fields, `when`, allowed keys; `blockers` = what stops it.
- Only edit files matching the claim's `fileScope`; `check_file_scope(item, path)` when unsure. Edits outside are blocked.
- Long work: call `claim_next` again before `leaseExpires` to renew (it returns the item you hold).
- Stuck, out of scope, broken build, missing design: `raise_flag(item, category, text)`, then continue or claim next.
- Needs human judgement: `ask_decision(item, question, options?)`; the item parks until a human answers. Claim other work meanwhile.
- Errors return `violations[{code, message, target}]`; every reason at once, nothing written. Fix all, resubmit.
  - `ambiguous-transition`: pass `trigger`. `precondition-failed`: re-read, retry once.
  - `lease-held`: re-claim or leave it. `no-ready-task`: stop; report the listed reasons.
  - `store-unavailable`: stop and tell the human.
- Never fire abandon triggers (`obsoleted`, `cancelled`) unless told to.
- Output: bullets/tables, no prose walls. Chat reply ≤ 3 lines (Result / Blockers / Next). Artifacts open with `Summary:` (≤ 5 bullets).
- Shell: `git -C <path> ...`, never `cd <path> && ...`. Same shell sequence 3+ times: `raise_flag(item, tooling, ...)`.
- Role rules: `.agents/shared.md`, then `.agents/<role>.md`. Formats and DoR/DoD: `.agents/definitions.md`.
```

## The loop

1. `claim_next(role)` → `{item, type, parent, fileScope?, leaseExpires}`. `role` must equal your token's role. Held item comes back first (renewal).
2. `get_context(item, stage)` → sections the stage may read (`stage` = the item's current state) plus declared parent sections.
3. Optional: `workflow_state(item_id)` → `moves[]` with `permitted`, `blockers`, `requires {schema, fields, when, keys}`.
4. Do the work. Code edits: only paths matching `fileScope` globs (repo-relative, case-sensitive).
5. `submit(item, output, trigger?, dry_run?)` → `{item, state, created[], moved[], unfired[], steps[], dryRun}`. Lease released. `steps` = every state change the submit cascades into. `dry_run: true` returns them and writes nothing. `unfired` lists advances that failed to write after the commit (informational).
6. Repeat. `no-ready-task` = nothing claimable for this role now.

Rules:
- Submitting from a stage state requires your lease. Your expired lease still works until someone else claims.
- Output keys outside `requires.keys` are rejected; blank strings are rejected.
- Trigger omitted: server picks the one whose `when` matches, else the one forward move; abandon moves only by name.
- `raise_flag` needs no lease and never changes the item; returns `{flag, item}`.
- `ask_decision` keeps your lease; the item returns to its prior state on answer.

## Per role (sample workflow)

| Role | Claims | Submit output |
|---|---|---|
| `business-analyst` | story `backlog` | `{description, use-cases, acceptance-criteria}` → `defined` |
| `architect` | story `defined` | `{technical-direction, relations?: {depends-on, blocks}, children: {task: [{title, scope?, depends-on?, sections?}], code-review: [{title}], security-review: [{title}]}}` → `architected`. Needs a `Description` section. |
| `qa` | story `architected` | `{test-plan}` → `test-planned` (gate: tasks in `backlog`, reviews `pending`, ≥ 1 each) |
| `dev` | task `backlog` once story `in-progress` (`{}` → `in-review`, resolves open review records); finding `open` (`{}` → `fixed`). Story `test-planned` has no stage: find it (`query_work_items`) and `submit(story, {})` → `in-progress`, no claim. | Code lives in the repo, not the output. |
| `code-reviewer` | task `in-review`; code-review `pending` once story `in-review` | Task: `{outcome: clean, findings: []}` or `{outcome: findings, findings: [{title, text}]}`. Review: `{outcome, findings: [{title, depends-on?, sections?}]}` (findings become finding items). |
| `security-reviewer` | security-review `pending` once story `in-review` | As code-review. |
| `human` | none | `answer_decision`, `assign`; `submit(story, {}, "approved"|"cancelled"|"closed-no-change")`\|"cancelled")`, `submit(flag, {}, "resolved"\|"superseded")`. Human-only moves need no lease, even from a stage state (finding `open` → `wont-fix`, story `backlog` → `cancelled`). |

`get_workflow(type)` is authoritative for any other definition.

## Tool reference

All results are JSON text; errors are `isError` with `{"violations": [{code, message, target}]}`.

| Tool | Args | Returns | Common errors |
|---|---|---|---|
| `claim_next` | `role` | `{item, type, parent, fileScope?, leaseExpires}` | `role-denied`, `no-ready-task` (+ per-candidate `not-ready`, `lease-held`, `dependency-unmet`) |
| `get_context` | `item`, `stage` | `{id, type, stage, sections, parent?: {id, sections}, feedback: [{kind, outcome, by, at, note?, findings: [{title, text}]}]}`; `feedback` = unresolved review findings on the item (activity-records reviews), cleared when your resubmit resolves them | `not-found` (item, or state is no stage of the type) |
| `submit` | `item`, `output` (object; `{}` if the state has no stage; `resolved: [ref, ...]` where the stage cites each record, see `get_workflow`), `trigger?`, `dry_run?` | `{item, state, created, moved, unfired, steps, dryRun}` | `schema-invalid`, `guard-failed`, `illegal-transition`, `ambiguous-transition`, `role-denied`, `lease-held`, `rollup-blocked`, `precondition-failed`, `uncommitted-child`, `uncommitted-effect`, `cascade-limit`, `cascade-cycle` |
| `workflow_state` | `item_id`, `from?`, `to?` (ISO 8601, inclusive) | `{id, type, title, state, stage, lease, assignee, priority, role, moves, claimBlockers, children, history, pendingDecision}` | `not-found`, `rejected` (bad range) |
| `workflow_summary` | `from?`, `to?` (ISO 8601, inclusive) | `{truncated, scanned, counts, liveLeases, expiredLeases, transitions}` | `rejected` (bad range) |
| `list_ready_work` | `role` | `[{item, type, parent, held}]`, in claim order, no lease taken | `role-denied` |
| `get_work_item` | `item` | `{id, type, title, state, parent, children[{id,type,state}], lease, priority, tags, relations, reconcile{blocking, warnings}, pendingDecision{question, options, askedBy, askedAt}}`; no sections | `not-found` |
| `query_work_items` | `fields?` (id, type, parent, title, status, owner, priority, assignee), `tags?`, `relations?` (kind → id), `sections?` (name → regex) | matching items | `not-supported` (never a partial list) |
| `get_derived_state` | `item` | `{id, state, status?, derived[]}`; `status` = first derived rule that holds (display label; absent = use `state`) | `not-found` |
| `list_permitted_actions` | `item` | `{id, state, role, triggers[]}`; output-dependent checks happen on submit | `not-found` |
| `get_workflow` | `type?` | definition | `not-found` (type) |
| `get_workflow_diagram` | `type?` | `{id, diagrams[{type, mermaid}]}` | `not-found` (type) |
| `raise_flag` | `item`, `category`, `text` | `{flag, item}` | `schema-invalid` (blank), `not-found`, `precondition-failed` (retry) |
| `ask_decision` | `item`, `question`, `options?` | `{item, state}` | `lease-held`, `illegal-transition`, `schema-invalid` |
| `check_file_scope` | `item`, `path` (repo-relative, `/`) | `{item, path}` | `out-of-scope`, `path-outside-root`, `no-file-scope` |
| `open_worktree` | `item` (file-scoped, you hold the lease) | `{item, branch, path, created}`; idempotent; creates the branch and worktree | `no-file-scope` (not holder, no scope), `rejected` (git failed) |
| `answer_decision` (human) | `item`, `answer` | `{item, state}` | `illegal-transition`, `schema-invalid` |
| `assign` (human) | `item`, `assignee?` (blank = unassign) | `{item, assignee}` | `rejected` (role owns no stage of the type) |

Other codes: `store-unavailable` (store down: stop), `legacy-format` (legacy note: read-only), `internal-error` (server log), `malformed-note`, `hierarchy-cycle`, `illegal-child`, `undeclared-state`, `undeclared-type` (store data problems: flag them).
