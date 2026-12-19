# Workflow loop

Claim, work, submit. Tools only; never the note files. Index: the Workflow block in your instructions file.

## Identity

- Server tools list a `token` argument: every call needs `token: "<yours>"`. Use only the token you were given, never another actor's.
- No `token` argument listed: the server knows you. Pass none.
- Work items live in the workflow server. Never read or edit work-item notes directly.

## The loop

1. `claim_next(item?, include?)` returns `{item, type, parent, fileScope?, leaseExpires, state, context, warnings?}`, plus `moves[]` when `include: ["moves"]`.
   - Role comes from your token.
   - A held item renews first (same payload again).
   - Otherwise the pick is the lower priority, then the older item, then the id, across all your claim states.
   - Pass `item` to re-claim one item. If it is not claimable you get `no-ready-task`, never a different item.
   - `state` is the state after the claim.
   - `context` is what `get_context(item, state)` returns.
   - `moves[]` lists the moves you may fire from `state` (the claim itself excluded), each `{trigger, to, requires?, side?}`. `requires.shape` is the compact output shape.
2. `get_context(item, stage)` only to re-read the stage, or to fetch one parent part: `get_context(item, stage, part, parent=true)`.
   - The claim result already carries the claim context and the parent index.
   - Criteria appear in `context.parts.criteria` as `AC1: text` lines when the stage lists them. Reviews cite those ids.
3. Optional: `get_item(item, include: ["moves"])` returns `moves[]`. Each move has `permitted`, `blockers` and `requires {schema?, shape?, fields?, when?, keys?, entryTypes?, entryFields?}`.
   - `requires` and `blockers` are omitted when empty. `blockers` is absent on a permitted move.
   - `keys` lists only the keys the move's output schema accepts.
   - `entryTypes` and `entryFields`: the types an `items`/`children` list may file, and the fields one entry may carry.
   - A side move has no `to` (it is pruned when null) and `side: true`: the state stays, and it may still write the item.
   - `reconcile{blocking, warnings}` is item-wide: any `blocking` entry makes every move `permitted: false`.
   - Claim results leave out `blockers`. `get_item` shows why a move is stopped.
4. Do the work. Code: only `fileScope` paths ([shell-and-scope.md](shell-and-scope.md)).
5. `submit(item, output, trigger?, dryRun?, include?)` returns `{item, state, created?, moved?, unfired?, steps, dryRun, leaseExpires?, warnings?, done?}`.
   - `include: ["moves"]` adds `moves[]`: your submit moves on the new state, same shape as the claim result's. Never sent on `dryRun`.
   - `done: true`: you have no move left on this item, so move on. Absent on `dryRun`.
   - `unfired`: cascades that failed after the commit.
   - `dryRun: true` is a check that writes nothing. It validates the output against the stage's output schema and guards, then returns every problem or the state changes the submit would cascade into.
   - A dry run skips side-effecting `before` commands, each listed as a `before-skipped` warning, and a guard behind one is not checked. A later `before`, `if` or step that needs a value captured (`as:`) from a skipped command is skipped and warned too.
   - Leaving a claimed state releases the lease. `ask` keeps it through resume. `escalated` releases it as the item parks, so the producer can claim after the answer. In `awaiting-decision` only the holder can `release`.
6. Repeat. `no-ready-task` means nothing is claimable now.

### Move shape

`requires.shape` reads one field per line, two spaces per nesting level: `name?: <type>  # <description>`.

| Notation | Meaning |
|---|---|
| `?` after the name | optional |
| `{...}` object | closed, unless a `*: <type>` line is present |
| `<type>[]` | array; `[1+]` means at least one |
| `a \| b` | enum or const values (JSON literals) or alternatives |
| `one of required: items \| children` | a root `oneOf` of required sets |
| `string /^[0-9a-f]{7,40}$/`, `integer (1..5)` | pattern, format and bounds trail the type |

```text
commit?: string /^[0-9a-f]{7,40}$/  # Commit hash of the work, once merged.
```

## Reply parts (`include`)

- An absent key means none. Any key holding `null`, `[]` or `{}` is left out of every reply, at any depth, whether or not you asked for it (no blockers, nothing created, no warnings, no feedback). `false` and `0` stay.
- A listing (`query_work_items` `items`/`counts`, `get_workflow` `view=creates` `items`) still sends its result list as `[]` when empty.
- `claim_next`, `submit`, `get_item` and `create_item` take `include?: string[]`.

| `include` | Reply |
|---|---|
| omitted | default parts |
| `[]` | identity keys only |
| named parts | exactly those parts plus identity keys |

- Need a submit shape (`requires.shape`)? Pass `include: ["moves"]` on `claim_next`, `submit` or `get_item`. Without it no moves come back.
- `get_item` defaults: id, type, label, state, parts, parent, stageRole, lease, assignee, priority. Also selectable: moves, reconcile, claimBlockers, derived, relations, children, history, role.
- An unknown part is refused `invalid-argument` (target `include`), nothing written. The refusal comes after the general argument checks and before any refusal from the tool's own logic (guards, `not-found`).
- Parts per tool: [tool reference](../tool-reference.md#reply-parts-include).

## Rules

- Only `claim_next` takes a lease. A submit from a claimed state needs your live lease, else it is refused.
  - Expired: `claim_next(item)` again. It works while nobody else holds the item.
  - Renew before `leaseExpires`.
  - Human moves take no lease.
- Output keys outside `requires.keys` are rejected. Blank strings are rejected.
- A refused output is one `schema-invalid`: `Condition 'output-valid' is not met: ` followed by up to three problems joined by `; `, each `<path>: <problem>` (for example `$.commit: ...`).
- A value that fits none of its accepted shapes is one problem listing them: `$.criteria[1]: fits none of its accepted shapes: Expected type(s): 'String' but actual is 'Number' | Expected type(s): 'Object' but actual is 'Number'`. A value that fits one shape adds no problem for the others.
- An output that is not a JSON object is also `schema-invalid`. Send `{}` when the state takes none.
- Trigger omitted: the server picks the matching `when`, else the forward move. Always name the trigger for `ask`, `answer` and moves that abandon an item (such as `obsoleted`).
- Never fire a move that abandons an item unless told to.
- Review `note`: optional, non-blank. Non-blocking findings on `clean` go here. `findings` are blockers. See [review.md](review.md).
- Before a submit that may be refused, call `get_item` and check `blockers` and `permitted`.

### Errors

A refusal returns `violations[{code, message, target}]` and writes nothing. Fix all, then resubmit.

| Code | Do |
|---|---|
| `ambiguous-transition` | pass `trigger` |
| `stale-token`, `plan-stale`, `plan-contended` | someone else wrote the item: re-read, retry once |
| `lease-held`, `lease-not-held` or `lease-not-expired` (expired, held by another actor, nobody holds it) | re-claim or leave it |
| `no-ready-task` | stop; report the listed reasons |
| `store-unavailable` | stop and tell the human |

## Escalation

The moves below exist only where your workflow declares them: check `moves`. Names are those of the `default` preset (`aw setup --preset default`). No such move: stop on that item and tell the human in your report.

- Out of scope, upstream defect, broken build, missing design:

  ```text
  submit(item, {"items": [{"type": "flag", "title": "<text>", "category": "<category>", "description": "<text>"}]}, "report-issue")
  ```

  Then continue other work. Shorthand: `report-issue(category, text)`. No lease; the item stays untouched. Optional `signature` (`category|role|rule`) groups repeats for `aw improve`.
- Categories: `scope-question` `design-gap` `goal-deviation` `not-ready` `test-gap` `build-failure` `security-concern` `tooling`.
- Human judgement needed:

  ```text
  submit(item, {"items": [{"type": "decision", "title": "<question>"}]}, "ask")
  ```

  The item parks until a human answers. Always name the trigger; never guess. Claim other work meanwhile. Agents cannot `answer`.
- Claimed an item by mistake, or cannot do it: `submit(item, {}, "release")` frees your lease and leaves the item where it is.

## Filing several items (`items`)

`items: [{key?, type, title, <field>?}]` files new entries only, of any type the action's output allows (`get_item` `requires.entryTypes`, `entryFields`). Prefer it over `children`.

- Each entry becomes a child of the item you submit.
- Id: `<submitting item id>.<key>`, or `<submitting item id>.<n>` (next free number) without a `key`.
- Child type with an `id-format` (see `get_workflow`): that format decides the id. `key` then only names the entry for links, and `<submitting item id>.<key>` in `depends-on` still resolves to the numbered id.
- `key`: starts with a letter, then letters, digits, `-` or `_`; 64 characters at most; unique in the submit. Refused: `invalid-key`, `duplicate-key`.
- A field the workflow does not declare: `undeclared-part`. A value its schema refuses: `invalid-part`.
- `parent` and every system field (`id`, `state`, `claimed-by`, ...) on an entry are refused (`invalid-input`).
- A filed child changes through its own move on that child (`get_item` `moves`). Resubmitting the parent leaves it alone. Where the move requires an open child of a type, one must remain (`missing-open-child` otherwise).
- A bad entry refuses the whole submit; nothing is written.

Link field (`depends-on`): an existing item is its plain id. An entry of the same submit is `<submitting item id>.<key>`.

```json
{
  "key": "b",
  "type": "<type>",
  "title": "...",
  "depends-on": ["PROJ-044.a"]
}
```

## Creating new top-level work (`create_item`)

- Only if your role is named in a type's `create:`. Otherwise neither tool is listed for you (`role-denied`).
- `get_workflow(view=creates)` returns `items: [{type, schema, ...}]`: what you may create. Read the schema.
- `create_item(type, output)` returns `{id, type, state}`. `output` is `title` plus the schema's fields, nothing else. Never name a type, parent, id or creator: they are unknown fields (`schema-invalid`, the schema refuses them). The id is allocated; the creator is your token.
- A refusal lists every reason at once and writes nothing. Fix all, resubmit.
- A refused create (role, schema, guard, a rolled-back store write) spends no id. Only a lost race (another create took a later number first) can skip one. An id is never reused.
- No lease needed. The new item is `initial`-state and claimable by its roles at once.

## Link names

- Valid names come from the workflow's `links:` catalog. An undeclared name is refused and the catalog is listed.
- Also refused: wrong source or target type, over-cardinality, a forbidden cycle.
- Write a relation once, on the source. The other side appears under the link's `inverse` in `get_item`. Never write both.
- A relation target must be an existing item id, else `not-found`.

## Operator connection

Whole-store reports (`workflow_summary`, `check_relations`, `get_role_tools`) are not agent tools. They exist only on a server launched with `Server:Profile=operator`, for a token whose role is in the workflow's `operators:` list (absent: roles holding no claim). Agents never see them; ask a human to run the report.

## Tool reference

Every tool with its arguments, results and errors: [tool reference](../tool-reference.md).
