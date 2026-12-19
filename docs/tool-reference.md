# Tool reference

Every MCP tool the server offers, by launch profile.

- Each call also takes `token` (see [user guide: minting identity tokens](user-guide.md#minting-identity-tokens)).
- Words: [glossary](glossary.md). Workflow keys: [workflow reference](workflow-reference.md).
- Each `aw` verb maps to a tool: [CLI reference](cli-reference.md#tool-verbs).

## Two launch profiles

`Server:Profile` picks the tool surface. Default `agent`; any value other than `agent` or `operator` fails at start.

| Profile | Tools | For |
|---|---|---|
| `agent` (default) | `claim_next`, `get_item`, `get_context`, `submit`, `query_work_items`, `check_file_scope`, `create_item`, `assign`, `get_workflow` | Agents and humans working items |
| `operator` (`Server:Profile=operator`) | `workflow_summary`, `check_relations`, `get_role_tools`, `list_pending_plans`, `resolve_plan`, `resume_plans` | Whole-store reports, role audits, recovery of crashed plans |

- A tool is registered only in its profile. An agent connection offers no operator tool, and an operator connection offers no agent tool. Calling an unregistered name is an MCP unknown-tool error.
- Operator tools also check the caller's role against the workflow's top-level `operators:` list. Another role gets `role-denied`. The starter presets `kanban` and getting-started name `human` as their operator.

  | `operators:` | Who may call operator tools |
  |---|---|
  | absent | Every role that holds no claim |
  | `[role, ...]` | Those roles |
  | `[]` | No one |

- No profile lists a mint tool. Minting needs the private signing key, so only `aw mint` and `aw mint-token` sign tokens.

## Who gets which tool (agent profile)

Derived from the definition, per role. A tool a role cannot use is neither listed nor callable (`role-denied`). The role always comes from your token. No tool takes a `role` argument, except `get_role_tools`, which looks one up.

| Tool | Who gets it |
|---|---|
| `get_item`, `query_work_items`, `get_context` | Every role |
| `get_workflow` | `view=outline`, `full`, `diagram`: definition readers (top-level `definition-readers: [role, ...]`; absent = every role that holds no claim, such as the orchestrator). `view=creates`: any role a `create:` permits. Agents are guided by `get_item(item)` instead. |
| `claim_next` | Roles holding at least one claim |
| `submit` | Roles on any action (asking and answering are submits) |
| `assign` | Roles with an `answer` action (humans) |
| `check_file_scope` | Roles holding a claim on a `file-scope` type |
| `create_item` | Roles a type's `create:` permits |

Asks and answers are `submit` calls. There are no separate decision or worktree tools. `get_role_tools` (operator profile) lists the tools per role.

## Replies

- Every result is one JSON text block (MCP `TextContent`). There is no `structuredContent` and no `outputSchema`, so each payload reaches the agent once.
- List results keep the `{"items": [...]}` wrapper.
- A refusal is an `isError` result. `rules?` names the failed guards:

```json
{
  "violations": [
    {
      "code": "lease-not-held",
      "message": "Condition 'lease-claimed-by' is not met: nobody holds a lease; expected reviewer-1.",
      "target": "DEMO-1",
      "rules": ["lease-claimed-by"]
    }
  ]
}
```

## Tools

| Tool | Does |
|---|---|
| [`claim_next`](#claim_next) | Leases the next ready item, or renews your lease |
| [`get_item`](#get_item) | Reads one item |
| [`get_context`](#get_context) | Reads the parts a stage may see |
| [`submit`](#submit) | Moves an item with the stage's output |
| [`query_work_items`](#query_work_items) | Finds or counts items |
| [`get_workflow`](#get_workflow) | Reads the loaded workflow |
| [`create_item`](#create_item) | Creates a top-level item |
| [`check_file_scope`](#check_file_scope) | Checks a path against an item's file scope |
| [`assign`](#assign) | Pins an item to a role |
| [`workflow_summary`](#workflow_summary-operator) | Counts, leases and moves for the whole store |
| [`check_relations`](#check_relations-operator) | Lints stored links |
| [`get_role_tools`](#get_role_tools-operator) | Lists the tools each role may call |
| [`list_pending_plans`](#list_pending_plans-operator) | Lists plans a crash left open |
| [`resume_plans`](#resume_plans-operator) | Finishes or rolls back every crashed plan |
| [`resolve_plan`](#resolve_plan-operator) | Adopts or discards one crashed plan |

### `claim_next`

Leases the next ready item in a stage your role owns, or renews the lease you hold. The role comes from your token.

| Argument | Meaning |
|---|---|
| `item?` | Claim only this item. Without it, the next ready one. Never leases another item: a miss is `no-ready-task`. |
| `include?` | Reply parts to add ([reply parts](#reply-parts-include)). |

Call:

```json
{
  "include": ["moves"]
}
```

Reply:

```json
{
  "item": "DEMO-1",
  "type": "task",
  "leaseExpires": "2026-12-17T11:29:07+00:00",
  "state": "in-progress",
  "context": {
    "id": "DEMO-1",
    "type": "task",
    "stage": "in-progress",
    "parts": {
      "description": "Add a page that says hello."
    }
  },
  "moves": [
    {
      "trigger": "ready-for-review",
      "to": "in-review"
    }
  ]
}
```

- Keys: `item`, `type`, `parent`, `fileScope?`, `leaseExpires`, `state`, `context`, `warnings?`; `moves` with `include: ["moves"]`.
- `state` is the state after the claim. `context` is the `get_context` result for `state`. `moves` are what you may fire from it, `{trigger, to?, requires?, side?}`, with no `blockers`.
- A renewal returns the same payload.
- A candidate whose command fails, whose data is faulty or whose reconcile blocks it is skipped and the next one tried. Each skip adds `claim-skipped: <item>: <code> (<message>)` to `warnings`. Expected skips (`no-action`, a guard refusal, `role-denied`, `stale-token`, `link-unsatisfied`) stay silent.
- With `item`, a data fault or blocking finding returns that violation at once. A blocked item you hold returns its finding; the message ends with `; release it with submit trigger 'release'` when the workflow declares that move for you.
- Skip codes and the release move: [violation codes](#violation-codes).

Violations:

| Code | When |
|---|---|
| `role-denied` | The role holds no claim |
| `before-failed` | With `item`: a command of that item's claim failed |
| `no-ready-task` | Nothing claimable. The message lists each candidate with its reason: the unmet guard's own code (for example `parent-state`, `lease-held`) for an unmet guard, a dependency or a held lease, `no-action`, `role-denied`, `link-unsatisfied`, `stale-token`, or `corrupt-item` (an item in the claim state that cannot be decoded) |

### `get_item`

Reads one item.

| Argument | Meaning |
|---|---|
| `item` | Work item id |
| `includeTerminal?` | List terminal children. Default: they fold into `finishedChildren` |
| `from?`, `to?` | ISO 8601 (for example `2026-12-17T09:00:00Z`), inclusive. Filter `history` only |
| `include?` | Reply parts to send ([reply parts](#reply-parts-include)) |

Call:

```json
{
  "item": "DEMO-1",
  "include": ["moves"]
}
```

Reply:

```json
{
  "id": "DEMO-1",
  "type": "task",
  "label": "Write a hello-world page",
  "state": "in-review",
  "moves": [
    {
      "trigger": "review",
      "permitted": true,
      "side": true
    },
    {
      "trigger": "approve",
      "to": "done",
      "permitted": true
    },
    {
      "trigger": "changes-requested",
      "to": "open",
      "permitted": true
    }
  ]
}
```

- Always: `id`, `type`, `label` (the root `label:` part), `state`.
- Default: `parent`, `stageRole`, `lease{holder, expires, live}`, `assignee`, `priority`, `parts` (inline parts; read section and list parts with `get_context`).
- On request: `role`, `moves`, `reconcile`, `claimBlockers`, `derived`, `relations`, `children`, `history`.
- `moves` are the caller's own: `{trigger, to?, permitted, blockers?, requires?, side?}`. `to` is absent on a side move. The example is a reviewer after claiming: `permitted` is `true` only once you hold the lease the move needs.
- `blockers` is absent on a permitted move. `requires` is `{schema?, shape?, fields?, when?, keys?, entryTypes?, entryFields?}`; `shape` is the compact output shape, absent for a move with no output schema.
- `reconcile{blocking?, warnings?}` is absent when the item has no findings. `derived` lists the derived conditions that hold, the first being the display `status`. `children` are the non-terminal ones, with `finishedChildren[{type, state, count}]`.

Violations:

| Code | When |
|---|---|
| `not-found` | Unknown item |
| `corrupt-item` | The item exists but cannot be decoded |
| `rejected` | Bad `from`/`to` range |

A child that cannot be decoded is not listed. `reconcile.warnings` carries a `corrupt-item` entry naming it.

### `get_context`

Reads the parts a stage may see.

| Argument | Meaning |
|---|---|
| `item` | Work item id |
| `stage` | Stage, named by its state |
| `part?` | Name of one declared parent part to fetch in full (exact name). Needs `parent=true` |
| `parent?` | `true` with `part`: read from the parent item |

Call:

```json
{
  "item": "DEMO-1",
  "stage": "in-progress"
}
```

Reply:

```json
{
  "id": "DEMO-1",
  "type": "task",
  "stage": "in-progress",
  "parts": {
    "description": "Add a page that says hello."
  }
}
```

- Full shape: `{id, type, stage, parts?, parent?: {id, index: [{name, chars}]}, feedback?, lastReview?}`.
- `parts` maps part name to text for each part the stage's `context` lists and the item holds. A list part such as `criteria` is one line per entry, for example `AC1: text`.
- `feedback` holds unresolved review findings, `[{kind, outcome, by, at, note?, findings?: [{title, text}]}]`. It is absent when there are none, and cleared when your resubmit resolves them.
- `lastReview` has the same shape: the latest review with findings or a note, resolved or not. It is absent when there is none.
- With `part` and `parent=true` the reply is `{id, type, stage, part: {name, text}}`.

Violations:

| Code | When |
|---|---|
| `not-found` | Unknown item, or `stage` is no stage of the type |
| `part-not-readable` | The part is not in the stage's parent list, is misspelled, blank or absent from the parent, or `parent` is not `true` |

### `submit`

Moves an item with the stage's output. Every failing reason is returned and nothing is written, or the item moves, your lease is released and parents advance by rollup.

| Argument | Meaning |
|---|---|
| `item` | Work item id |
| `output` | Object per the stage's output schema. `{}` if the action takes none. Where the action cites records, `resolved: [ref, ...]` (see `get_item` `moves[].requires`) |
| `trigger?` | The move to fire. Needed only when more than one applies (see `moves` in `get_item`) |
| `dryRun?` | Check only: validates output against the stage's output schema and guards and returns every problem, or the state changes the submit would cascade into. Writes nothing. Runs no side-effecting `before` command: each one skipped is a `before-skipped` warning, its veto not checked |
| `include?` | Reply parts to add ([reply parts](#reply-parts-include)) |

Call:

```json
{
  "item": "DEMO-1",
  "output": {},
  "trigger": "ready-for-review"
}
```

Reply:

```json
{
  "item": "DEMO-1",
  "state": "in-review",
  "steps": [
    {
      "item": "DEMO-1",
      "from": "in-progress",
      "to": "in-review"
    }
  ],
  "dryRun": false,
  "done": true
}
```

- Keys: `item`, `state`, `created?`, `moved?`, `unfired?`, `steps`, `dryRun`, `leaseExpires?`, `warnings?`, `done?`; `moves` with `include: ["moves"]`. `created`, `moved`, `unfired` and `warnings` are absent when empty. Absent means none.
- `done: true` means no move is left: stop. `done` and `moves` are absent on a dry run.
- A refused submit is the plain error reply, whatever `include` says.

Violations: `schema-invalid`, the failing guard's code (see Checks in the [workflow reference](workflow-reference.md)), `illegal-transition`, `ambiguous-transition`, `role-denied`, `uncommitted-child`, `uncommitted-effect`, `cascade-limit`, `command-failed`, `undeclared-part`, `invalid-part`. Causes and fixes: [violation codes](#violation-codes).

### `query_work_items`

Finds or counts items matching every given predicate. With no predicate it lists every item of a declared type.

| Argument | Meaning |
|---|---|
| `fields?` | System fields: `id`, `type`, `parent`, `status`, `owner`, `assignee`, `priority` |
| `parts?` | Part name to value. A scalar part equals it, a list part contains it |
| `relations?` | Relation kind to target id |
| `match?` | Part name to regex over the part's text |
| `ready?` | Only items you could claim now, in `claim_next` order: held by you first, then priority, `created-at`, id. A role with no claim route gets an empty list |
| `sentBack?` | Only items with review send-backs (outcome `findings`), most send-backs first, equal counts in `claim_next` order |
| `from?`, `to?` | ISO 8601, inclusive. Both need `sentBack` |
| `groupBy?` | `type`, `state`, `parent`, or `stage` (send-backs per type and stage; needs `sentBack`). Counts instead of a list |

Call:

```json
{
  "fields": {
    "type": "task",
    "status": "open"
  },
  "ready": true
}
```

Reply:

```json
{
  "items": [
    {
      "id": "DEMO-2",
      "type": "task",
      "label": "Add a footer",
      "state": "open",
      "held": false
    }
  ],
  "truncated": false
}
```

- List reply: `{items: [{id, type, label, state, parent, held?, sendBacks?}], truncated}`. With `groupBy`: `{counts: [{type, key, count}], truncated}`.
- `ready=true`: `held` means you hold the lease; no lease is taken. A side-effecting `before` command is not run, so a claim can still fail.
- An item the scan cannot decode is in neither `items` nor `counts`. The reply adds `unreadable: [{code: "corrupt-item", message, target}]`, and with `groupBy` a `warning` naming those ids. `unreadable` and `warning` are absent when nothing was unreadable.
- A predicate the store cannot answer is `not-supported`, never a partial list.
- Send-back counts: [user guide](user-guide.md#day-to-day).

Violations:

| Code | When |
|---|---|
| `not-supported` | The store cannot answer a predicate |
| `rejected` | Bad `groupBy`, or `from`/`to`/`stage` without `sentBack` |

### `get_workflow`

Reads the loaded workflow.

| Argument | Meaning |
|---|---|
| `type?` | Item type for `outline`, `full` and `diagram`. Omit for every type |
| `view?` | `outline` (default), `full`, `diagram` or `creates` |

| View | Returns |
|---|---|
| `outline` | Per type: states, claims, `transitions` (`from` lists, `roles: ["everyone"]`, output keys). No `type` gives a type index |
| `full` | Adds guards, effects, child events, derived rules |
| `diagram` | `{id, diagrams[{type, mermaid}]}` |
| `creates` | `{items: [{type, schema, binds?}]}`: the types your role may create (item type, input schema, section each field fills). `items` is `[]` when none. Any role. A schema is sent whole |

`outline`, `full` and `diagram` are for definition readers only.

Violations: `not-found` (type), `role-denied`, `rejected` (unknown `view`).

### `create_item`

Creates a new top-level item of a type your role may create (list them with `get_workflow(view=creates)`).

| Argument | Meaning |
|---|---|
| `type` | Item type |
| `output` | Object per the type's create schema: `title` plus its declared parts. `criteria` is an array of strings |
| `include?` | Accepted; `create_item` has no selectable parts |

Call:

```json
{
  "type": "task",
  "output": {
    "title": "Write a hello-world page",
    "description": "Add a page that says hello."
  }
}
```

Reply:

```json
{
  "id": "DEMO-1",
  "type": "task",
  "state": "open"
}
```

Violations:

| Code | When |
|---|---|
| `not-found` | Unknown type |
| `rejected` | Type blank |
| `role-denied` | The role may not create this type |
| `schema-invalid` | `output` is not an object, or the schema refused it |
| a guard code | A guard refused it |

A value that fits none of its accepted shapes is one problem listing them: `$.criteria[1]: fits none of its accepted shapes: Expected type(s): 'String' but actual is 'Number' | Expected type(s): 'Object' but actual is 'Number'`. A value that fits one shape adds no problem for the others.

### `check_file_scope`

Checks a repo-relative path against the file scope of an item you hold a live lease on.

| Argument | Meaning |
|---|---|
| `item` | Work item id you hold |
| `path` | Path relative to the repo root, `/`-separated |

Call:

```json
{
  "item": "DEMO-1",
  "path": "src/pages/hello.html"
}
```

An allowed path returns `{item, path}`, the same two values. Violations: `out-of-scope`, `path-outside-root`, `no-file-scope`.

### `assign`

Pins an item to a role that owns one of its type's stages, so that role's `claim_next` picks it first and other roles skip it. State and lease are unchanged.

| Argument | Meaning |
|---|---|
| `item` | Work item id |
| `assignee?` | Role to assign. Blank or omitted unassigns |

Call:

```json
{
  "item": "DEMO-1",
  "assignee": "reviewer"
}
```

Reply:

```json
{
  "item": "DEMO-1",
  "assignee": "reviewer"
}
```

- Only roles with an `answer` action may call it, so the workflow needs one. A move leaves the assignment alone; an action that runs `unassign` clears it.
- Violation `rejected`: the role holds no claim on the type. A role that claims an item pinned to another is told to unassign it or have the assignee claim it.

### `workflow_summary` (operator)

Whole-store summary: per type and state counts, live and expired leases, moves across items.

| Argument | Meaning |
|---|---|
| `from?`, `to?` | ISO 8601, inclusive. Filter moves |

Returns `{truncated, scanned, counts?, liveLeases?, expiredLeases?, transitions?}`. Violations: `rejected` (bad range), `role-denied`.

### `check_relations` (operator)

Lints stored links. No arguments.

Returns `{truncated, scanned, findings: [{kind, item, itemState, target?, relation?}]}`, obsolete items included.

| `kind` | Meaning |
|---|---|
| `dangling-relation` | The target matches no item |
| `unknown-parent` | The parent matches no item |

`findings` is a result list: `[]` when clean, never absent. Violation: `role-denied`.

### `get_role_tools` (operator)

Lists the tools each role may call in the agent profile. Generate role tool allowlists from it so they match server-side enforcement.

| Argument | Meaning |
|---|---|
| `role?` | Role to look up. Omit for every role |

Returns `{roles: [{role, tools}]}`. Violations: `not-found` (role), `role-denied`.

### `list_pending_plans` (operator)

Lists plans a crash left open. No arguments.

Returns `{items: [{planId, touches, creates, live, leaseUntil}]}`. `live: true` means another process still holds the plan's lease. `items` is `[]` when none. Violation: `role-denied`.

### `resume_plans` (operator)

Finishes or rolls back every crashed plan. No arguments. A live plan is skipped with `plan-live`; a crashed plan waits for its lease to expire.

Returns `{completed, rolledBack, unresolved, plans: [{planId, result, reason?}]}`. `plans` is `[]` when none.

| `result` | Meaning |
|---|---|
| `completed` | The plan was finished |
| `rolledBack` | The plan was undone |
| `unresolved` | Left open |
| `refused` | A live plan, reason `plan-live` |

Violation: `role-denied`.

### `resolve_plan` (operator)

Adopts or discards one crashed plan.

| Argument | Meaning |
|---|---|
| `planId` | Plan id from `list_pending_plans`; matches `^[A-Za-z0-9._-]+$` |
| `resolution` | `adopt` finishes the plan, `discard` undoes it |

Returns the same shape as `resume_plans`, for the one plan. Violations: `role-denied`, `unknown-plan`, `plan-not-open`, `plan-live`, `invalid-resolution`.

## Reply parts (`include`)

- `claim_next`, `get_item`, `submit` and `create_item` take `include?: string[]`, the reply parts to send by name. Omitted sends the default parts; `[]` the always-sent keys only; names send exactly those parts plus the always-sent keys.
- `moves` is never a default: pass `include: ["moves"]` on `claim_next` or `submit` when you need the move list.
- Names match exactly. One unknown name refuses the whole call and writes nothing: `invalid-argument`, target `include`, message `Unknown reply part '<x>' for <tool>; valid: ...`.
- An unknown `include` is refused after the general argument checks and before any refusal from the tool's own logic, so a missing argument is reported first and an unknown `include` beats `not-found` or a failing guard.
- An always-sent name is accepted and changes nothing. A part with no value is absent: see [Omitted keys](#omitted-keys).
- Command line: `aw claim --include moves`, `aw get <id> --include moves --include history`.

### `claim_next` reply parts

Always: `item`, `type`, `parent`, `fileScope`, `leaseExpires`, `state`, `context`, `warnings`.

| Part | Keys | Default |
|---|---|---|
| `moves` | `moves` | no |

### `get_item` reply parts

Always: `id`, `type`, `label`, `state`. `includeTerminal`, `from` and `to` apply when `children` or `history` are sent.

| Part | Keys | Default |
|---|---|---|
| `parts` | `parts`, `truncatedParts` | yes |
| `parent` | `parent` | yes |
| `stageRole` | `stageRole` | yes |
| `lease` | `lease` | yes |
| `assignee` | `assignee` | yes |
| `priority` | `priority` | yes |
| `role` | `role` | no |
| `moves` | `moves` | no |
| `reconcile` | `reconcile` | no |
| `claimBlockers` | `claimBlockers`, `claimWarnings` | no |
| `derived` | `derived` | no |
| `relations` | `relations` | no |
| `children` | `children`, `finishedChildren` | no |
| `history` | `history` | no |

### `submit` reply parts

Always: `item`, `state`, `created`, `moved`, `unfired`, `steps`, `dryRun`, `leaseExpires`, `warnings`, `done`.

| Part | Keys | Default |
|---|---|---|
| `moves` | `moves` | no |

### `create_item` reply parts

Always: `id`, `type`, `state`. No selectable parts: any `include` name except an always-sent one is refused (`valid: none`).

## Errors before a tool runs

The server reports these before or outside a tool's own logic. The `message` says what to do; no log reading is needed.

| Code | Message starts | Do |
|---|---|---|
| `invalid-token` | `No token supplied.`, `Token malformed:`, `Token expired at <UTC time>.`, `Token not recognised (bad signature; server key from <source>).` or `(not valid yet).` | Obtain a fresh token and retry. `target` is `token`. |
| `invalid-argument` | `Missing required argument 'X'. Received: a, b. Expected parameters: name (type, required\|optional), ...` or `Argument 'p' must be T, got K. Expected parameters: ...` | Fix the named argument (`target`, top-level) and retry. Nothing was run. |
| `internal-error` | `Unexpected failure: <exception message>` (your token shown as `[token]`) | Not your input. Retry once; if it repeats, flag it. The stack trace is in the server log only. |

Every other code: [violation codes](#violation-codes).

## Omitted keys

- Every reply (success and error, MCP and `aw`) drops any key whose value is `null`, `[]` or `{}`, at any depth. An absent key means none.
- `false`, `0` and `""` are kept, so `dryRun: false` and `truncated: false` stay. Array elements are never removed.
- A listing keeps its result list when empty, so "found nothing" differs from "no such key". Only these top-level keys:

| Tool | Result keys |
|---|---|
| `query_work_items` | `items`, `counts` |
| `check_relations` | `findings` |
| `get_role_tools` | `roles` |
| `resume_plans` | `plans` |
| `resolve_plan` | `plans` |
| `list_pending_plans` | `items` |
| `get_workflow` | `items` |

- A JSON Schema inside `get_workflow` `view=creates` is sent whole.
- `workflow_summary` is not a listing: on an empty store `counts`, `liveLeases`, `expiredLeases` and `transitions` are absent.

## Output shape size

`requires.shape` replaces the raw JSON Schema in agent-facing payloads. For the shipped sample schemas the shape is 0.17 to 0.58 of the minified JSON for schemas of 200 characters or more.
`SchemaShapeTests` asserts the shape is smaller for every schema of 200 characters or more, and smaller in total.

## Send-back report and release

- `query_work_items(sentBack=true, groupBy="stage")` counts review send-backs per type and stage; see [day-to-day](user-guide.md#day-to-day).
- The `release` trigger takes `{}` in every state and refuses any other key (`schema-invalid`). Only the holder can release, and a blocking reconcile does not stop it. See the [workflow reference](workflow-reference.md).

## Violation codes

A refused call returns `{"violations": [{"code", "message", "target", "rules?"}]}`. `invalid-token`, `invalid-argument` and `internal-error` are in [errors before a tool runs](#errors-before-a-tool-runs). Guard codes (`lease-held`, `lease-not-held`, `lease-not-expired`, `section-missing`, ...) are listed under Checks in the [workflow reference](workflow-reference.md).

| Code | Cause and fix |
|---|---|
| `store-unavailable`, `circuit-open` | Store unreachable, or writes paused after repeated faults. Check the store folder or Obsidian; stderr has details. |
| `stale-token`, `plan-stale`, `plan-contended`, `rolled-back`, `apply-failed` | The item changed between read and write, or a plan failed. Re-read and retry. |
| `plan-pending`, `plan-live`, `unknown-plan`, `plan-not-open` | A crashed plan covers the item, or recovery was refused. An operator runs `resolve_plan` (`aw resolve-plan`) or `resume_plans`; a live plan waits for its lease to expire. |
| `corrupt-item` | A note or file cannot be decoded. Reads by id refuse; searches skip it. Repair or remove it. |
| `no-ready-task` | Nothing claimable; the message lists each candidate's reason. A role with no claim route always gets it. |
| `before-failed` | A command of the named item's claim failed. The message has the output tail. |
| `ambiguous-transition` | Several triggers fit. Pass `trigger`; `ask` and `answer` are always named. |
| `undeclared-part`, `invalid-part` | The submit writes an undeclared field or an invalid value. Drop or fix it; `moves[].requires.entryFields` lists allowed entry fields. |
| `invalid-input`, `missing-open-child` | An entry carries a system field such as `id`, or a required child type has no open child. Revise or retire the child with its own move. |
| `illegal-transition`, `role-denied`, `link-unsatisfied`, `no-action`, `schema-invalid`, a guard code | Move not allowed, wrong role, guard or link unmet, or output invalid. `schema-invalid` also covers an output that is not a JSON object. Read `moves[].requires` and `blockers`, or `submit(..., dryRun: true)`. |
| `cascade-limit` | A submit would fire more than `cascade.max-steps` events. Preview with `dryRun`, fix the effects, or raise the limit. |
| `command-failed` | A catalog command could not run or exited non-zero. The message names the cause. |
| `item-out-of-scope` | The credential is bound to one item and the call does not name it. |
| `unknown-item`, `item-exists`, `not-creatable`, `undeclared-type`, `illegal-child`, `hierarchy-cycle` | Item or type rules refuse the call. Check id, type and parent. |
| `rejected`, `not-found`, `not-supported` | Bad argument, unknown id or type, or an unsupported query. |
| `undeclared-move`, `unfired-rollup` (warnings) | A history move the definition no longer has, or a rollup that did not fire. Nothing refuses; inspect with `get_item`. |
| `undeclared-state`, `unreachable-state`, `malformed-note`, `malformed-lease`, `untracked-history`, `unknown-assignee`, `part-not-readable` | Store data disagrees with the definition (under `reconcile`). Fix the item. |
| `uncommitted-child`, `uncommitted-effect` | A submit wrote children or effects, then the commit failed. Retry; remove orphans by hand. |
| Load error `lease-leak` | A claimed state has no action that leaves it with `lease-release`. See [build a workflow](build-a-workflow.md#common-mistakes). |
| Hook blocks every edit | No or several live leases on a file-scoped item, or a path out of scope. `claim_next` first; one file-scoped item per actor. |
| Server exits 1 at start | Bad options, `Workflows:` not exactly one entry, or a workflow, catalog or store that fails to load. Read stderr. |
