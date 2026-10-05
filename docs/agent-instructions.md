# Agent instructions

For an AI agent working through the AgentWorkflow MCP server. Operator setup: [user-guide.md](user-guide.md).

## Copy-paste block (CLAUDE.md / system prompt)

```markdown
## Workflow (AgentWorkflow MCP)
- Every call to this server needs `token: "<your minted token>"` as an argument. It carries your identity (role/actor); the server rejects any call without it. Fill in the token you were given for this persona; never reuse another persona's token.
- Work items live in the workflow server. Never read/edit vault notes directly; use its tools only.
- Loop: `claim_next(role)` → `get_context(item, stage=<item state>)` → do the work → `submit(item, output, trigger)`.
- Before submitting: `workflow_state(item_id)`; `moves[]` lists each trigger you may name; your move's `requires` = schema, fields, `when`, allowed keys; `blockers` = what stops it.
- Only edit files matching the claim's `fileScope`; `check_file_scope(item, path)` when unsure. Edits outside are blocked.
- Long work: call `claim_next` again before `leaseExpires` to renew (it returns the item you hold).
- Stuck, out of scope, broken build, missing design: `raise_flag(item, category, text)`, then continue or claim next.
- Needs human judgement: `submit(item, {"items": [{"type": "decision", "title": "<question>"}]}, "ask")`; the item parks until a human answers. Always pass `"ask"` (never inferred). Claim other work meanwhile.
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
2. `get_context(item, stage)` → sections the claim's `context` declares (`stage` = the item's current state, i.e. the claim state) plus an index (`name`, `chars`) of the declared parent sections. Fetch one with `get_context(item, stage, section, parent=true)` only when needed.
3. Optional: `workflow_state(item_id)` → `moves[]` with `permitted`, `blockers`, `requires {schema, fields, when, keys}`.
4. Do the work. Code edits: only paths matching `fileScope` globs (repo-relative, case-sensitive).
5. `submit(item, output, trigger?, dry_run?)` → `{item, state, created[], moved[], unfired[], steps[], dryRun}`. Lease released unless the action keeps it (`ask` does). `steps` = every state change the submit cascades into. `dry_run: true` returns them and writes nothing. `unfired` lists advances that failed to write after the commit (informational).
6. Repeat. `no-ready-task` = nothing claimable for this role now.

Rules:
- Submitting from a claim state requires your lease. Your expired lease still works until someone else claims. Human-only moves need none.
- A claim that moves the item to another state is lazily taken back after its lease expires, by `claim_next`/`list_ready_work` sweeps; a claim that stays in place is not. Renew before `leaseExpires`.
- Output keys outside `requires.keys` are rejected; blank strings are rejected.
- Trigger omitted: server picks the one whose `when` matches, else the one forward move. Claims, `ask`, `answer` and abandon moves (`obsoleted`, `cancelled`) are never inferred: name them.
- Review `note`: optional non-blank string on review actions; non-blocking findings on a `clean` pass go there. `findings` is for blockers.
- `raise_flag` needs no lease and never changes the item; returns `{flag, item}`.
- `ask` files a `decision` child whose `title` is your question and keeps your lease; the item returns to its prior state when a human answers. Agents may not `answer`.


## Filing several items (`items`)

- `items: [{key?, type, title, parent?, scope?, sections?, <link>?: [...]}]`: one list, any types the action's output allows. Prefer it over `children`.
- `key`: your own label for a new entry (`[A-Za-z][A-Za-z0-9_-]{0,63}`), valid in this submit only, never stored.
- Link to another new entry with `"@key"`: `{"key": "b", "type": "task", "title": "...", "depends-on": ["@a"]}`. An existing item is its plain id. Same for `parent`: `"@key"` = under that new entry; omitted = under the item you submit.
- Mention a new entry in text with `{@key}`, e.g. a section saying `build {@a} first`; it becomes the allocated id, also in your own item's sections written by this submit. Backslash before it keeps it literal.
- Unknown key, duplicate key, cycle, or an unknown `{@key}`: refused naming the entry key, nothing written.
- `id` without `key` revises an existing child (no keys or markers on it). Both on one entry is refused.
- Result `warnings`: a new entry whose title matches an open same-type item (case, whitespace ignored). Still stored; check it is not a duplicate.

## Link names

- Valid link names (`relations` keys, child `depends-on`) are the workflow's `links:` catalog; an undeclared name is refused with the declared names listed. Other refusals: wrong source/target type, over-cardinality or forbidden cycle (`rejected`, nothing stored).
- Write a relation once, on its source. The other side appears under the link's `inverse` name in `get_work_item`; never write both directions.

## Per role (`samples/kanban.basic.workflow.yaml`)

Triggers are the action names; pass them as `trigger` where not inferred.

| Role | Claims | Submit output |
|---|---|---|
| `business-analyst` | story `backlog` | `defined`: `{description, use-cases, acceptance-criteria}` → `defined` |
| `architect` | story `defined` | `architected`: `{technical-direction, relations?: {depends-on, blocks}, items: [{key?, type: task, title, scope?, depends-on?, sections?}, {type: code-review, title}, {type: security-review, title}]}` → `architected`. Needs a `Description` section. |
| `qa` | story `architected` | `test-planned`: `{test-plan}` → `test-planned` (gate: tasks in `backlog` or `obsolete`, reviews `pending` or `obsolete`, ≥ 1 each) |
| `dev` | task `backlog` once story `in-progress` (`submitted`: `{commit?}` → `in-review`, resolves open review records; `submitted-light` → `done` when the task scope is wholly inside the `docs` path set, else `submitted`, name the trigger); finding `open` (`fixed`: `{}`). Story `test-planned` has no claim: find it (`query_work_items`) and `submit(story, {}, "started")` → `in-progress`. | Code lives in the repo, not the output. |
| `code-reviewer` | task `in-review`; code-review `pending` once story `in-review` | Task: `{outcome: clean, findings: [], note?}` or `{outcome: findings, findings: [{title, text}], note?}`. Review: `{outcome, findings: [{title, depends-on?, sections?}]}` (findings become finding items). Triggers `approved` / `changes-requested`. |
| `security-reviewer` | security-review `pending` once story `in-review` | As code-review. |
| `human` | none | `assign`; `submit(decision, {"answer": "..."}, "answer")`; `submit(story, {}, "approved"\|"cancelled")`; `submit(flag, {}, "resolved"\|"superseded")`; finding `wont-fix`; `submit(task\|code-review\|security-review, {}, "obsoleted")` (leaf `obsoleted` is human-only in the kanban samples; stage roles get `role-denied`). `cancelled` on a story sweeps every open descendant. Human-only moves need no lease, even from a claim state. |

Every claiming role may `ask`. `get_workflow(type, full=true)` is authoritative for any other definition.

## Tool reference

All results are JSON text; errors are `isError` with `{"violations": [{code, message, target}]}`.

| Tool | Args | Returns | Common errors |
|---|---|---|---|
| `claim_next` | `role` | `{item, type, parent, fileScope?, leaseExpires}` | `role-denied`, `no-ready-task` (+ per-candidate `not-ready`, `lease-held`, `dependency-unmet`) |
| `get_context` | `item`, `stage`, `section?`, `parent?` | `{id, type, stage, sections, parent?: {id, index: [{name, chars}]}, feedback: [{kind, outcome, by, at, note?, findings: [{title, text}]}]}`; `feedback` = unresolved review findings on the item (activity-records reviews), cleared when your resubmit resolves them. `lastReview` (same shape, or null) = the latest review activity with findings or a note, resolved or not: a re-reviewer reads prior blockers and notes there after the producer resubmitted. With `section` + `parent=true`: `{id, type, stage, section: {name, text}}` for one declared parent section (exact name) | `not-found` (item, or state is no stage of the type), `section-not-readable` (section undeclared, misspelled, blank, absent from the parent, or `parent` not true) |
| `submit` | `item`, `output` (object; `{}` if the action takes none; `resolved: [ref, ...]` where the action cites each record, see `get_workflow(full=true)`), `trigger?`, `dry_run?` | `{item, state, created, moved, unfired, steps, dryRun}` | `schema-invalid`, `guard-failed`, `illegal-transition`, `ambiguous-transition`, `role-denied`, `lease-held`, `rollup-blocked`, `precondition-failed`, `uncommitted-child`, `uncommitted-effect`, `cascade-limit`, `cascade-cycle`, `command-failed` |
| `workflow_state` | `item_id`, `from?`, `to?` (ISO 8601, inclusive) | `{id, type, title, state, stage, lease, assignee, priority, role, moves, claimBlockers, children, history}` | `not-found`, `rejected` (bad range) |
| `workflow_send_backs` | `item_id?`, `from?`, `to?` (ISO 8601, inclusive) | `{byStage: [{type, stage, count}], byItem: [{id, count}], truncated}`; send-backs = review outcome `findings`, most first; `item_id` never sent back gives count 0 | `rejected` (bad range or id), `not-found` |
| `workflow_summary` | `from?`, `to?` (ISO 8601, inclusive) | `{truncated, scanned, counts, liveLeases, expiredLeases, transitions}` | `rejected` (bad range) |
| `check_relations` | none | `{truncated, scanned, findings: [{kind, item, itemState, target?, relation?}]}`; `kind`: `dangling-relation` (target matches no item), `missing-parent`, `unknown-parent`; empty `findings` = clean; obsolete items included | none |
| `list_ready_work` | `role` | `[{item, type, parent, held}]`, in claim order, no lease taken | `role-denied` |
| `get_work_item` | `item` | `{id, type, title, state, parent, children[{id,type,state}], lease, priority, tags, relations, reconcile{blocking, warnings}}`; no sections | `not-found` |
| `query_work_items` | `fields?` (id, type, parent, title, status, owner, priority, assignee), `tags?`, `relations?` (kind → id), `sections?` (name → regex) | matching items | `not-supported` (never a partial list) |
| `get_derived_state` | `item` | `{id, state, status?, derived[]}`; `status` = first derived rule that holds (display label; absent = use `state`) | `not-found` |
| `list_permitted_actions` | `item` | `{id, state, role, triggers[]}`; output-dependent checks happen on submit | `not-found` |
| `get_workflow` | `type?`, `full?` | outline by default: per type states, claims, transitions (triggers, roles, when, output keys) and a `detail` pointer; `full=true`: the whole definition (guards, effects, gates, advances, derived rules, children). Not role-aware | `not-found` (type) |
| `get_workflow_diagram` | `type?` | `{id, diagrams[{type, mermaid}]}` | `not-found` (type) |
| `raise_flag` | `item`, `category`, `text` | `{flag, item}` | `schema-invalid` (blank), `not-found`, `precondition-failed` (retry) |
| `check_file_scope` | `item`, `path` (repo-relative, `/`) | `{item, path}` | `out-of-scope`, `path-outside-root`, `no-file-scope` |
| `assign` (human) | `item`, `assignee?` (blank = unassign) | `{item, assignee}` | `rejected` (role holds no claim on the type). An assignment lasts until the item's next transition unless the action declares `keep-assignee`. A role that claims an item pinned to another gets `Item is assigned to '<role>', not '<claimer>'. Unassign it (blank assignee) or have '<role>' claim it.` |
| `get_role_tools` | `role?` (omit = every role) | `{roles: [{role, tools[]}]}` | none |

Failures the server reports before or outside a tool's own logic. The `message` says what to do; no log reading needed:

| Code | Message starts | Do |
|---|---|---|
| `invalid-token` | `No token supplied.`, `Token malformed:`, `Token expired at <UTC time>.`, `Token not recognised (bad signature).` / `(not valid yet).` | Obtain a fresh token and retry. `target` is `token`. |
| `invalid-argument` | `Missing required argument 'X'. Received: a, b. Expected parameters: name (type, required\|optional), ...` or `Argument 'p' must be T, got K. Expected parameters: ...` | Fix the named argument (`target`, top-level) and retry. Nothing was run. |
| `internal-error` | `Unexpected failure: <exception message>` (your token shown as `[token]`) | Not your input. Retry once; if it repeats, flag it. The stack trace is in the server log only. |

Other codes: `store-unavailable` (store down: stop), `legacy-format` (legacy note: read-only), `malformed-note`, `hierarchy-cycle`, `illegal-child`, `undeclared-state`, `undeclared-type` (store data problems: flag them).
