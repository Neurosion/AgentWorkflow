# Workflow YAML reference

Every key a workflow file can hold.

- Step-by-step authoring: [build a workflow](build-a-workflow.md).
- One tested sample per feature: [`samples/features/`](https://github.com/Neurosion/AgentWorkflow/blob/main/samples/features/FEATURES.md).
- Terms: [glossary](glossary.md). Tools: [tool reference](tool-reference.md). Settings: [configuration](configuration.md).

Check a file without a server:

```text
validate-workflow --file <path> [--commands <catalog.yaml>]
```

- Load errors carry the YAML path ([Errors](#errors)).
- YAML aliases and anchors are rejected.
- The server serves one workflow, read once at startup.

## Root keys

| Key | Meaning |
|---|---|
| `id` | Workflow id. Tokens are bound to it. |
| `roles` | Role names. Built in: `system` (event actions and effect-driven moves; never a session). |
| `role-sets` | Named groups of roles. Built in: `everyone` (every declared role), `claimers` (every role that can hold a claim). |
| `definition-readers` | Roles that may call `get_workflow`. Absent: every role holding no claim. `[]`: nobody. |
| `operators` | Roles that get the operator tool profile. Absent: every role holding no claim. `[]`: nobody. |
| `actions` | Action templates ([Actions](#actions)). |
| `types` | Item types ([Types](#types)). |
| `links` | Relation catalog ([Links](#links)). |
| `parts` | The fields an item may hold, each a JSON Schema ([Parts](#parts)). |
| `label` | The part that names an item ([Parts](#parts)). |
| `path-sets` | Named glob lists ([Path sets](#path-sets)). |
| `cascade` | `max-steps: N`: most state changes one submit may cause, else `cascade-limit`. Default 50. |
| `version` | Optional. Only `1` is valid. |

```yaml
version: 1
role-sets:
  approvers: [reviewer, human]
definition-readers: [human]
operators: [human]
path-sets:
  docs: ["docs/**/*.md", "*.md"]
cascade:
  max-steps: 20
```

## Worked example

Roles `architect`, `dev`, `human`. This file loads as is.

```yaml
id: pipeline
roles: [architect, dev, human]

actions:
  claim:
    lease: true
  leave:
    if:
      lease-claimed-by: true
    do: [lease-release]
  obsoleted:
    roles: human
    to: obsolete
    do: [lease-release]

label: title
parts:
  title:
    type: string
    pattern: "\\S"
    title: Title
  description:
    type: string
    contentMediaType: text/markdown
    title: Description
  technical-direction:
    type: string
    contentMediaType: text/markdown
    title: Technical Direction

types:
  story:
    initial: backlog
    shared:
      - in: non-terminal
        actions:
          obsoleted:
    states:
      backlog:
        context:
          parts: [description]
        actions:
          claim:
            roles: architect
          architected:
            uses: leave
            roles: architect
            to: in-progress
            if:
              sections-present: Description
            output:
              schema: schemas/story-architected.json
              children:
                items:
                  types: [task]
      in-progress:
        actions:
          tasks-complete:
            roles: system
            on: child-settled
            to: in-review
            if:
              children:
                type: task
                all-in:
                  class: satisfies-dependencies
                min: 1
      in-review:
        actions:
          approved:
            roles: human
            to: done
      done:
        satisfies-dependencies: true
      obsolete: {}
    derived:
      - name: in-development
        state: in-progress
        when:
          - children: task
            any-in: backlog

  task:
    initial: backlog
    shared:
      - in: non-terminal
        actions:
          obsoleted:
    states:
      backlog:
        context:
          parent: [technical-direction]
        actions:
          claim:
            roles: dev
            if:
              parent-in: in-progress
          submitted:
            uses: leave
            roles: dev
            to: done
      done:
        satisfies-dependencies: true
      obsolete: {}
```

`get_workflow(view=diagram)` draws the loaded definition as Mermaid.

## Concepts

| Concept | Meaning |
|---|---|
| State | `types.<t>.states.<s>`. A state with no action that moves to a different state is terminal. Nothing else declares it. |
| State class | A selector over a type's states: `terminal`, `non-terminal`, `satisfies-dependencies`, `satisfies-siblings` (no state may be named one). A selector is a state name, a list of names and class words, or `class: <word>`. |
| Claim | An action with `lease`. No `to` takes the lease in place. `claim_next` fires it. The holder then submits the work by trigger name. |
| Lease | `{owner, expires, claimed}`. Default duration 1h. An expired lease is claimable by anyone. |
| Readiness | The item is in the right state for the caller's claim role, is not assigned to another role, has no foreign live lease, and passes the claim's `if` guards (`parent-in`, a link's `deps-satisfied`). `claim_next` and `query_work_items ready=true` skip items that fail. |
| Claim order | One queue per role and actor, merging every claim route of the role: items you hold under a live lease first (a claim renews them), priority (effective: a child uses its top-level parent's, its own field is ignored; lower first, unset last), `created-at` (oldest first; an item created before the stamp existed comes before every stamped one), item id. A role with no claim route has an empty queue: `no-ready-task`, and `query_work_items ready=true` lists nothing. `claim_next`, `query_work_items ready=true` and the run loop read the same queue. |
| Side action | `side: true`: an action that stays in place. Loading refuses `to`, `lease`, `return-to` and `do` on it, and leaves it out of shared `for:` entries, link `if` gates, the lease-leak check and the holder-guard check. Its output is not restricted: it may write parts and file children. It needs a lease only if its own `if` names `lease-claimed-by`. Tools flag a move `side` when it leaves the state and does not return, with or without the keyword, so in-place moves such as `definition-revised` and `priority-set` show it too ([glossary](glossary.md)). |
| Assignment | `assign` (humans) pins an item to a role that can claim the type. Other roles' claims are refused until an action runs `unassign`. |
| File scope | A type with `file-scope: <part>` carries globs in that part (an array of strings). The PreToolUse hook blocks edits outside the actor's live file-scoped lease. |

### Priority

Only top-level items (story, spike) are ranked. Children take their top-level parent's priority. The sample workflow ranks stories and spikes with the in-place move `priority-set` (`{priority: integer >= 0 | null}`, roles `architect` and `human`; lower is sooner, `null` clears). Children have no such move (`no-action`). `get_item` and `query_work_items` `priority` stay the item's own field.

### Context

`context: {parts, parent}` on a state, or per role under `as`, names declared parts. An undeclared name fails load (`undeclared-part`).

```yaml states
backlog:
  context:
    parts: [description]
    parent: [technical-direction]
```

- `get_context(item, stage=<claim state>)` returns the `parts` as text keyed by part name, and an index (name, chars) of the declared parent parts.
- A list part such as `criteria` renders one line per entry (`AC1: text`). It is omitted when the item has none.
- `get_context(item, stage, part, parent=true)` fetches one parent part. Anything else is `part-not-readable`.

### Submit

One submit runs these steps in order.

1. Output is validated.
2. The item moves.
3. Output is written.
4. Effects apply.
5. `on: child-settled` actions run on the parents.

Any failure returns every reason and writes nothing. `submit(..., dryRun: true)` writes nothing and runs only read-only commands ([Dry runs and guards](#dry-runs-and-guards)).

### Derived labels

- `derived: [{name, state, when: [...]}]` on a type. See the `derived` block in the [worked example](#worked-example).
- The same name twice is OR.
- A `when` entry holds one condition.

| Condition | Meaning |
|---|---|
| `children: <type>` with `all-in`, `any-in` or `none-in: <selector>`, `min?` | Children of the type meet the quantifier. |
| `lease: held` or `lease: free` | Lease state. |
| `activity: <kind>`, `outcome?`, `unresolved?` | Activity records of the kind. |

## Types

| Key | Meaning |
|---|---|
| `description` | Optional text for people: what the type is. The export carries it. The engine never reads it. See [Descriptions](#descriptions). |
| `display` | Optional name people read for the type: `Research (spike)`. Blank and non-text values are refused as for `description`. The export carries it (the type name when absent). The engine never reads it. |
| `initial` | State a new item starts in. Required. |
| `states` | States and their actions ([States](#states)). Required. |
| `id-format` | Id template for children of this type filed under a parent. See below. |
| `root` | `{id-prefix, id-width}`: ids of root items, for example `IDEA-001` (`id-width` defaults to 1). Required with `create`. |
| `create` | `{roles, output, if?, do?}`: who may `create_item` a root item of this type and what the submit carries. No `create`: `not-creatable`. `get_workflow(view=creates)` lists a role's types. |
| `shared` | Rules expanded onto many actions or states ([Shared rules](#shared-rules)). |
| `derived` | Read-model labels ([Derived labels](#derived-labels)). |
| `holds` | Constraints ([Constraints](#constraints)). |
| `file-scope` | The part holding the item's file globs, an array-of-strings part: `file-scope: scope`. |
| `parts` | Per-type refinements of declared parts ([Parts](#parts)). |

Child ids are `<parent>.<key>` for a keyed entry, else `<parent>.<n>`, unless the child type sets `id-format`. Root ids come from `root` and the store counter.

`id-format` example: `"{parent}-T{n}"` gives `PROJ-044-T1`.

- `{parent}` and `{n}` appear once each, with text between them. Other characters are letters, digits, `.`, `_`, `-`.
- `{n}` is one past the highest number among the parent's children that fit the format.
- Applies to `output.children` and `review.findings: {child-items}`.
- A bad format fails at load (`invalid-value`).

```yaml
types:
  idea:
    description: A rough idea waiting to be worked.
    display: Rough idea
    root:
      id-prefix: IDEA-
      id-width: 3
    create:
      roles: [dev, human]
      output:
        # Properties `title` and `summary`, each a declared part.
        schema: schemas/idea-create.json
    initial: open
    states:
      open:
        actions:
          claim:
            roles: dev
          finish:
            uses: leave
            roles: dev
            to: done
      done:
        satisfies-dependencies: true
```

Ids are `IDEA-001`, `IDEA-002`, and so on.

```yaml
types:
  finding:
    id-format: "{parent}-F{n}"
```

### Descriptions

`description:` is optional on a type, a state, an action and a root `actions:` template. It is text for people: the engine never reads it, and `aw export-workflow` carries it on the type, state and move.

- Kept as written, no trim. Block scalars (`|`, `>`) are kept as parsed.
- Blank, `null`, a list, a map, or an unquoted number or `true`/`false` is `invalid-value` at the key's path. Quote such text: `"5"`.
- A template's text is inherited by each use; the use's own text replaces it. `as:` variants, each event of an `on:` list and the `fire` route of an action share the action's text.
- The handler move the engine adds to every state when the workflow uses effects has no text.

## States

| Key | Meaning |
|---|---|
| `description` | Optional text for people: what the state means. The export carries it. |
| `actions` | The moves from this state ([Actions](#actions)). |
| `satisfies-dependencies` | `true`: an item here satisfies a dependency on it. |
| `satisfies-siblings` | `true`: `children` guards may select the state by class. |
| `context` | `{parts, parent}`: the parts a stage reads ([Context](#context)). |
| `output` | The `output` of the state's own actions ([Output](#output)). |
| `as` | Per-role context: `as: {<role>: {context: {...}}}`. |

```yaml states
in-review:
  description: A reviewer is checking the work.
  satisfies-siblings: true
  context:
    parts: [summary]
  as:
    architect:
      context:
        parts: [technical-direction]
```

## Actions

An action is a move. It says who (`roles`, required), where (`to`), under which checks (`if`, `when`) and with which writes (`output`, `effects`, `do`). The key under `actions:` is the trigger a submit names.

| Key | Meaning |
|---|---|
| `description` | Optional text for people: what the move does. The export carries it. A template's text is inherited by each use; the use's own text replaces it. |
| `roles` | One role, a list, a role set, `everyone`, `claimers`, `system`. |
| `to` | Target state. `return` ([Return](#return)). Absent: in place. |
| `uses` | Borrow a template under another name. |
| `if` | A guard or a list of guards ([Guards](#guards)). All must hold. |
| `lease` | Take a lease: `true` (1h) or an ISO 8601 duration such as `PT2H` (2 hours) or `PT30M` (30 minutes). |
| `when` | Route on one output field: `when: {outcome: clean}`. The submit then needs no trigger name. |
| `on` | `child-settled` or `lease-expired` (name or list): run on that event instead of a submit. `system` only. No `lease`, `output` or `when`. |
| `return-to` | State a later `to: return` lands on. |
| `output` | What the submit carries and writes ([Output](#output)). |
| `effects` | Writes on other items ([Effects](#effects)). |
| `do` | Steps after the move: `lease-release`, `lease-take`, `assign`, `unassign`. |
| `before`, `after` | Commands ([Commands](#commands)). |
| `side` | Marks a side action ([Concepts](#concepts)): `to`, `lease`, `return-to` and `do` are refused, and shared `for:` entries, link `if` gates, the lease-leak check and the holder-guard check skip it. Output is not restricted. `side: true` with an explicit `to: null` is refused; `side: false` with `to` is an ordinary move. |
| `as` | Per-role variant of the lease: `as: {dev: {lease: PT30M}}`. |
| `when-blocked` | Accepted and ignored. |

### Templates

- A template is a top-level `actions:` entry.
- A state action with the same name, or with `uses: <template>`, inherits its keys.
- `if` is ANDed after the template's. `do` and `effects` are appended. Every other key replaces the template's value whole.
- A bare name (`obsoleted:`) is the template as is.
- Templates may chain through `uses`.

### Evaluation order

Steps run in this order: guards (`lease-free` for a claim, then `when`, the output checks, then `if`), the move, lease take, output writes, effects, `return-to`, `do`.

State-level `as` varies context per role ([States](#states)).

```yaml actions
claim:
  roles: [dev, architect]
  to: building
  lease: PT2H
  as:
    dev:
      lease: PT30M
noted:
  roles: dev
  side: true
  output:
    children:
      items:
        types: [finding]
# Loads. `when-blocked` changes nothing.
skip:
  roles: human
  to: done
  when-blocked: wait
```

### Renaming or removing a move

- Items in flight stay claimable after a move is renamed, removed or re-sourced. Each history step that used an undeclared move is an `undeclared-move` reconcile warning and never refuses a claim or submit.
- A history that does not chain, a last step that misses the item's state, and a renamed or removed state still block (`unreachable-state`, `undeclared-state`).

## Shared rules

`shared:` on a type states a rule once. The loader expands it; nothing applies at run time.

- `for` form: adds `if` and `do` to every action it matches.
  - `for` is `moves`, `leaving` or `actions`.
  - Narrow with `in` (states), `roles` and `except` (action names).
- `in` + `actions` form: defines whole actions in every state `in` selects. A bare name is the root template.
- `for` entries apply after `actions` entries.
- An action that leaves a terminal state cannot be selected (`terminal-exit`).

A `for` entry takes these keys beside `in`.

| Key | Meaning |
|---|---|
| `for` | `moves` (actions with `to`), `leaving` (actions that leave the state) or `actions` (every action but a `side: true` action; an in-place action without the keyword is reached). A `side: true` action has no `to`, so `moves` and `leaving` never match it. |
| `roles` | Only actions whose every role is listed. |
| `except` | Actions to skip: a trigger or `state/trigger`. |
| `if` | Guards added before the action's own. |
| `do` | Steps added after the action's own. |

```yaml type
shared:
  # Every dev action that leaves a state checks the lease and releases it.
  - for: leaving
    roles: [dev]
    except: [claim]
    if:
      lease-claimed-by: true
    do: [lease-release]
  # Every non-terminal state gains `obsoleted`, so a human can end the item from anywhere.
  - in: non-terminal
    actions:
      obsoleted:
```

## Leases

A move does not touch the lease unless the action says so.

- `lease: true` or `lease: PT2H` on an action takes the lease. A claim also gets a `lease-free` guard.
- `lease-claimed-by` and `lease-free` are guards ([Guards](#guards)).
- `do: [lease-release]` frees the lease. A self loop (`to` the current state, or no `to`) omits the release and keeps the lease.
- `on: lease-expired` on a `roles: system` action runs when the lease passes its time.
  - It is a normal move: its declared effects fire and the parents' advance rules apply.
  - `claim_next` and `query_work_items` with `ready=true` trigger the scan.
- `release` takes `{}` and inherits no stage output. It needs no `output:`. An explicit `output:` on it fails load with `release-output`. Its inline check refuses any other key (`schema-invalid`).
- A human or orchestrator holds no lease, so its way out of a claimed state carries `lease-release` and no holder check.

Lease load errors `lease-leak` and `missing-holder-guard` are in [Errors](#errors).

```yaml states
backlog:
  actions:
    claim:
      roles: dev
      to: building
      lease: PT4H
building:
  actions:
    expire:
      roles: system
      on: lease-expired
      to: backlog
      do: [lease-release]
    release:
      uses: leave
      roles: dev
      to: backlog
    force-release:
      roles: human
      to: backlog
      do: [lease-release]
    built:
      uses: leave
      roles: dev
      to: done
```

## Return

- `to: return` moves to the origin: the stored `return-to`, else the source state of the last real entry in the history. A self loop or a return does not count. Neither exists: `no-origin`.
- `return-to: <state>` on an entering action sets where the return lands. Valid only when that state has a `to: return` action.
- A move into a different state without `return-to` clears a stale value.

```yaml actions
escalate:
  roles: dev
  to: awaiting-decision
  return-to: rework
  if:
    lease-claimed-by: true
  output:
    children:
      items:
        types: [decision]
```

## Guards

`if:` is one guard map or a list.

```yaml action
description: A person accepts the work.
roles: human
to: done
if:
  sections-present: Description
  no-unresolved: [review-pass]
```

- A refused submit reports every failing guard at once, one sentence per guard. The refusal carries the first failing guard's code ([Checks](#checks)).
- `before` steps stay first-veto.

| Guard | Argument and rule |
|---|---|
| `lease-claimed-by` | `true`. The caller holds a live lease. |
| `lease-free` | `true`. No live lease, or the caller holds it. |
| `sections-present` | Part names or section headings. Each part is present and not blank or empty (judged before output). Runs `part-has`. |
| `fields-present` | Output field names. Output carries the fields. |
| `no-unresolved` | Activity kinds. No open activity of those kinds. One violation per open record. |
| `parent-in` | State or list. Parent is in one of the states. On a claim it is a readiness check. |
| `children` | `{type, all-in\|any-in\|none-in: <selector>, min?}`. Direct children of `type` meet the quantifier. `min` defaults to 1 for `all-in`, so no children is not settled. A gate on children that may not exist (findings) needs `min: 0`. |
| `iterations` | `{of, fewer-than\|at-least: N, reset-on?}`. See [Round limit](#round-limit). |
| `scope-within`, `scope-outside` | Path-set name or list. See [Path sets](#path-sets). The type needs `file-scope`. |
| `holds` | `{<part>: <JSON Schema>}`. Each named part is present and fits its schema now, else `part-invalid`. |

`lease-claimed-by`, `sections-present`, `parent-in` and `children` appear in the [worked example](#worked-example). The rest:

```yaml actions
# The submit needs `answer` in the output and no open `review-pass` record on the item.
answered:
  uses: leave
  roles: dev
  to: done
  if:
    fields-present: [answer]
    no-unresolved: [review-pass]
# A human ends the item only while nobody else holds it.
abandoned:
  roles: human
  to: obsolete
  if:
    lease-free: true
  do: [lease-release]
# Claimable once the item holds two entries.
claim:
  roles: dev
  if:
    holds:
      criteria:
        minItems: 2
```

A link's `if` is added to the claim of every source type ([Links](#links)). `claim_next` skips a claim whose guards fail. `claimBlockers` says why.

## Checks

Every refusal the server makes is one of three classes.

- Guard: an entry under `if:`. No entry, no check. Every failing guard is named in one message.
- Key-driven: the loader adds the check because the key is present (`output: {schema: ...}`, `lease:`, `when:` and so on). Omit the key and the check is off. A `release` action always carries `output-valid` with an empty object.
- Invariant: the engine always runs it. No YAML key turns it off.

A link's own `if: {command, ...}` entry ([Links](#links)) is a guard too. A false result refuses with `link-unsatisfied` naming the link.

A catalog command used as a guard must carry `refusal-code: <kebab-case-code>`, else the definition fails to load (`missing-refusal-code`). A false result refuses with that code.

A test keeps the table equal to `ProductYamlLoader.GuardConditions` and `InjectedConditions`.

| Check | Class | Switched by | Code |
|---|---|---|---|
| `lease-claimed-by` | guard | `if: {lease-claimed-by: true}` | `lease-not-held` |
| `lease-free` | guard | `if: {lease-free: true}` | `lease-held` |
| `sections-present` | guard | `if: {sections-present: ...}` | `section-missing` |
| `fields-present` | guard | `if: {fields-present: ...}` | `field-missing` |
| `no-unresolved` | guard | `if: {no-unresolved: ...}` | `unresolved-children` |
| `parent-in` | guard | `if: {parent-in: ...}` | `parent-state` |
| `children` | guard | `if: {children: ...}` | `children-incomplete` |
| `iterations` | guard | `if: {iterations: ...}` | `iterations-exceeded` |
| `scope-within` | guard | `if: {scope-within: ...}` | `out-of-scope` |
| `scope-outside` | guard | `if: {scope-outside: ...}` | `out-of-scope` |
| `holds` | guard | `if: {holds: ...}` | `part-invalid` |
| `output-valid` | key-driven | `output.schema` | `schema-invalid` |
| `ids-are-children` | key-driven | `output.ids` | `not-a-child` |
| `review-valid` | key-driven | `output.review` | `criteria-uncovered` |
| `link-targets-valid` | key-driven | `output.link-targets` | `link-target-invalid` |
| `resolve-activities` | key-driven | `output.resolves` | `guard-failed` |
| `resolve-cited` | key-driven | `output.resolves` | `guard-failed` |
| `compare` | key-driven | `when` | `compare-failed` |
| `lease-free` | key-driven | `lease` | `lease-held` |
| `lease-take` | key-driven | `lease` | `guard-failed` |
| `lease-expired` | key-driven | `on: lease-expired` | `lease-not-expired` |
| `acyclic` | key-driven | `links: [{cycles: false}]` | the link constraint's code |
| `cascade-limit` | key-driven | `cascade: {max-steps: N}` (a default limit applies without it) | `cascade-limit` |
| `role gate` | invariant | none | `role-denied` |
| `child type rule` | invariant | none | `illegal-child` |
| `parent cycle` | invariant | none | `hierarchy-cycle` |
| `reconcile block` | invariant | none | the blocking finding's own code |
| `lost race` | invariant | none | `stale-token`, `plan-stale`, `plan-contended` |
| `store write validators` | invariant | none | the validator's code (`invalid-part`, `undeclared-part`, ...) |
| `identity verification` | invariant | none | `invalid-token` |
| `token-checked writes` | invariant | none | `stale-token` |
| `command allowlist` | invariant | none | `unknown-command` |

## Child events

An action with `on: child-settled` and an `if: {children: ...}` guard reacts to children.

- It runs for `system` when a child changes state, when a child is created, and when the item enters a state that has such an action.
- It is level-triggered: it acts only if its `if` holds.
- Chains cascade up the tree, bounded by `cascade.max-steps`.

The same `children` guard on an ordinary action is a gate. Put it on each action that moves into the state.

### Cascade limit

- A submit plans its whole cascade (effects, effects of moved items, parent actions) before writing.
- Too many steps refuses the submit (`cascade-limit`, the message lists the steps) and writes nothing.
- Writes are one record at a time, not atomic. If a write fails after the item commits, the cascade stops and `unfired` says why.

## Links

`links:` is the catalog of relations a submit may write. Unknown names are refused.

| Field | Meaning |
|---|---|
| `name` | Stored relation name. Unique. `blocks` and `blocked-by` are not accepted. |
| `sources`, `targets` | Item types that may start and end it. Required. |
| `cardinality` | `one` or `many`. |
| `cycles` | `false`: a submit that would close a cycle is refused. |
| `inverse` | How the target sees it. No collisions. |
| `if` | Checks added to the claim of every source type ([Link guards](#link-guards)). |

```yaml
links:
  - name: depends-on
    sources: [story, task]
    targets: [story, task]
    cardinality: many
    cycles: false
    inverse: required-by
    if:
      - command: deps-satisfied
        inputs:
          link: depends-on
          ancestors: true
        on: [claim]
```

- The relation is stored on the source only. `get_item` on the target lists it under `inverse`.
- No `if`: the link records a relation and enforces nothing.
- `deps-satisfied {link: <kind>}` holds when each target is in a `satisfies-dependencies` state. `ancestors: true` also checks the parent chain. A failing check refuses the claim (`link-unsatisfied`).
- Cardinality, cycles, source and target types are checked on every write.

### Link guards

Each entry of a link's `if`:

| Key | Meaning |
|---|---|
| `command` | Catalog or built-in command that must hold. Required. |
| `inputs` | The command's inputs. |
| `on` | Triggers of the source types that run the check. Default `[claim]`. |

## Output

`output:` on a state is inherited by its non-claim actions. An action's own `output` replaces it. A state's `output` fields are also what `when` and `fields-present` read.

| Key | Meaning |
|---|---|
| `schema` | JSON Schema draft 2020-12, path relative to the YAML. Validates the whole object. Blank strings are always rejected. See [Schema rules](#schema-rules). |
| `bind` | `{<property>: <part> \| {part?, mode?} \| null}`: how schema properties write parts ([Writing parts](#writing-parts)). Needs `schema`. |
| `activities` | Activity kinds the submit may record. Its output `activities: [{kind, outcome, note?}]` is added to the item. A `kind` not listed is refused. |
| `ids` | Output field names, each holding a list of this item's child ids. [Effects](#effects) read one with `named`. |
| `children` | New child items ([Children](#children)). |
| `resolves` | Close open activities: a kind, `{kind, cite: each}`, or a list. `cite: each` makes the submit carry `resolved: [<ref>...]` naming every open record of the kind. |
| `review` | `{covers?, of?, findings}` ([Review](#review)). |
| `link-targets` | `{same-parent?, satisfiable?}`: extra checks on link targets of filed items. `same-parent`: the target is a child of the submitter or an entry in this submit. `satisfiable`: the target is not in a terminal state without `satisfies-dependencies`. |

- Any other key is `unsupported`, as are `title`, `sections`, `edit`, `relations`, `items`, `feedback` and `criteria-of`. The message names the replacement. `scripts/convert-workflow.ps1` converts them.

```yaml actions
# Submit output: {"activities": [{"kind": "dev-note", "outcome": "done"}]}
noted:
  uses: leave
  roles: dev
  to: in-review
  output:
    activities: [dev-note]
# Submit output: {"resolved": ["<ref>", ...]}, naming every open `review-pass` record.
resubmitted:
  uses: leave
  roles: dev
  to: in-review
  output:
    resolves:
      kind: review-pass
      cite: each
```

### Schema rules

A standard validator (LateApexEarlySpeed.Json.Schema) evaluates the schema, so every draft 2020-12 keyword works. Deviations:

1. Every `$ref` and `$dynamicRef` must stay inside the schema (`#`, `#anchor` or `#/json/pointer` that resolves). A remote, file or relative-URI reference is refused. Nothing is ever fetched.
2. `pattern` matches anywhere in the string. Anchor it with `^...$` for a full match. The schema library's time limit applies and an overrun is reported as a problem. A `holds` pattern has its own 250 ms limit (`pattern-timeout`).
3. `format` is asserted, not only annotated. Known names include `date`, `date-time`, `uri`, `email`, `uuid`. Unknown names are ignored.
4. A keyword that no draft 2020-12 vocabulary defines (such as `minLenght`) is refused at load as `$.path: unknown keyword 'minLenght'`. The draft would ignore it. Data such as `properties` member names and `enum`, `const`, `default`, `examples` values is not checked.
5. Recursive `$ref` is allowed. A reference loop with no content is refused when a value is checked.

The schema is checked against the draft's metaschema at load and again at submit. A bad schema is `invalid-schema`. Problems read `$.path: reason`, with the library's wording.

### Writing parts

A move writes parts through its schema. The schema must set `"additionalProperties": false` (else `invalid-value` at load). A property it does not name is refused.

- A top-level schema property named after a declared part writes that part with mode `replace`. Absent or `null`: the part is left as it is.
- Every other property is move data. `when`, effects and commands read it. Nothing is stored.
- `bind:` changes that per property:

```text
bind:
  # The property writes another part (an alias).
  plan-text: description
  # Another of the part's `aw-edit` modes. `{part, mode}` sets both.
  criteria:
    mode: append
  # A part-named property stays move data.
  title: null
```

- The part's own schema checks the value, combined with the property's schema by `allOf`. The title rules (blank, one line, length) come from the `title` part's schema. The title is not trimmed.
- Mode operators are the `aw-edit` values ([Part keywords](#part-keywords)).
  - `concat` appends. `union` appends entries not already present.
  - `upsert-by` replaces the entry with the same key and appends the rest. `existing: true` refuses an unknown key with `unknown-id`.
  - `replace-by` makes the given list the part. A keyed entry must name a current entry (`unknown-id` otherwise). An unkeyed one is minted. Current entries not given are dropped.
- A key used twice is `invalid-edit`.
- A link part (`aw-link: <kind>`) replaces the item's links of that kind. Each target must exist, else `not-found`. The workflow declares the `links` part.
- Load refuses: a `bind` property the schema does not name, a system field, a mode the part does not offer, a list operator on a non-array part, two properties on one part, and `bind` without `schema`.

`criteria` is the part from [Parts](#parts), which offers `append`.

```yaml actions
  # schemas/story-refine.json declares properties title, summary and extra-criteria,
  # with additionalProperties: false.
refined:
  uses: leave
  roles: pm
  to: ready
  output:
    schema: schemas/story-refine.json
    bind:
      extra-criteria:
        part: criteria
        mode: append
```

### Children

`children: {<property>: {types: [<type>...], bind?, require?}}` files new child items.

Each entry of `output.<property>` is `{key?, type, title, <part>?}` with `type` in `types`.

- A new entry is filed under the submitting item, in the type's initial state.
- An entry property named after a part with `aw-mint` or `aw-key` goes through that part's writer in its default mode. `criteria: [text]` mints `AC1`, `AC2`, and so on.
- A link part (`aw-link`) stores its ids as the child's links of that kind, so a link's `if:` guard checks them.
- `bind: {<entry property>: <part> | {part?, mode?}}` routes other properties.
- The rest are copied as item fields and checked against their parts.

```yaml actions
architected:
  uses: leave
  roles: architect
  to: in-progress
  output:
    schema: schemas/story-planned.json
    children:
      items:
        types: [task]
    link-targets:
      same-parent: true
      satisfiable: true
```

### Child entry rules

- `key`: a letter first, then letters, digits, `-`, `_`; 64 at most.
  - It becomes the id suffix `<submitter>.<key>`.
  - For a type with `id-format` the id follows the format and the key only names the entry for links in the same submit.
  - Bad or repeated: `invalid-key`, `duplicate-key`.
- `id`, `parent` and every other system field (`state`, `claimed-by`, ...) in an entry are refused with `invalid-input`. `children` files new children only.
- `revise:` under `children` fails load (`unsupported`).
- `require: [<type>...]` must be a subset of `types` (else `invalid-value` at load).
  - After the submit, each listed type needs at least one child not in a terminal state, counting existing children and new entries. Otherwise `missing-open-child` lists every type missing.
  - It runs even when the list is empty.
  - Every check runs before any write. One refusal writes nothing.
- To link to an entry filed in the same submit, use its full id `<submitting item id>.<key>`. `link-targets` accepts it. With an `id-format` it is rewritten to the entry's numbered id.

A filed child changes through its own move declared in the workflow. The sample declares revise and retire templates in `samples/agentworkflow.workflow.yaml`.

### Review

- `review: {covers?: <part>, of?: item | parent, findings: activity-records | {child-items: <type>}}`.
- `findings` turns on two output fields:
  - `outcome`: `clean` or `findings`.
  - `findings`: `[{title, text}]` for activity records, `[{title, depends-on?}]` for child items.
- `covers` names an array part with `aw-key`. The review must account for its entries ([coverage](#acceptance-criteria-and-review-coverage)).
- `of` picks whose entries: the item's (default) or its parent's. It needs `covers`.
- A `findings` outcome needs at least one finding or one unmet entry. `clean` needs none.
- A finding takes no `sections`.
- The recorded activity kind is `review-pass`.
- An optional `note` is stored on the activity. A `clean` review keeps non-blocking remarks there.

```yaml states
in-review:
  output:
    schema: schemas/review.json
    review:
      covers: criteria
      findings:
        child-items: finding
  actions:
    claim:
      roles: reviewer
    approved:
      uses: leave
      roles: reviewer
      to: done
      when:
        outcome: clean
      if:
        children:
          type: finding
          all-in:
            class: terminal
          min: 0
    changes-requested:
      uses: leave
      roles: reviewer
      to: backlog
      when:
        outcome: findings
```

## Acceptance criteria and review coverage

Criteria are a `criteria` part on the item: an array of `{id, text}` with `aw-key: id`.

- A create supplies them with a `criteria` property in its schema. A state's `context: {parts: [criteria]}` shows them to the claiming agent.
- Each has an id `AC<n>` (regex `^AC[1-9][0-9]*$`) and text. The workflow declares a `criteria` part ([Parts](#parts)).
- The Obsidian store keeps them as `- AC1: text` bullets under the part's heading (`title`, here `Acceptance Criteria`). Another body part with that heading fails load (`part-unplaceable`).

### Rules

- Assignment: write criteria without ids and the server numbers them `AC1`, `AC2`, ... on write.
  - Ids you supply are kept.
  - Duplicates and malformed ids reject the whole submit with every one named.
  - A new id is above every id the item ever held (the `minted` high-water), so a dropped id is never reissued.
  - A redraft that resubmits the list keeps each id given as `{id, text}`, restores a dropped id up to the highest ever held, refuses an id above it with `unknown-id` and numbers a plain string or `{text}` as new.
- Edit (a `criteria` schema property, `bind` for another mode):
  - `replace` takes text or `{text, id?}`, `append` takes text, `patch` takes `{id, text}`.
- Reviews: every review output carries `met` and `unmet` (arrays of ids, either may be empty).
  - When `unmet` is non-empty it also carries `unmet-reasons` (object, id to reason).
  - `review: {covers: criteria, of: item | parent}` picks whose criteria are reviewed: the item's own (default) or its parent's.
- Coverage: every violation is returned at once, each naming the id.
  - Every criterion is in exactly one of `met` or `unmet`. One in neither is reported, as is an id that is not a criterion, in both lists, or twice in one list.
  - Every `unmet` id needs a reason. An empty or whitespace-only reason counts as missing. A reason for an id not in `unmet` is reported.
  - Ids match exactly: `ac1` is not a criterion.
- Outcome: `clean` needs `findings` and `unmet` both empty.
  - Each unmet id becomes a finding: an activity record (title the id, text the reason) or a child titled `<ID>: <reason>`.
  - `outcome: findings` with `unmet` empty and a non-empty `findings` stays valid.
- A review schema lists `met`, `unmet` and `unmet-reasons` as properties (`met`, `unmet` required).
- A type constraint on the covered part is checked on the reviewed item. `minItems` failing is `too-few-criteria`. An absent required part is `missing-criteria`.

Example review output.

```json
{
  "outcome": "findings",
  "met": ["AC1"],
  "unmet": ["AC2"],
  "unmet-reasons": {
    "AC2": "No test covers the empty list."
  },
  "findings": []
}
```

## Constraints

`holds:` on a type lists JSON Schemas (draft 2020-12) over the item's parts by name. Each must hold for every item of the type the plan writes, in the state it ends in. A failure refuses the whole move and nothing is written.

```yaml type
holds:
  - schema:
      properties:
        tags:
          maxItems: 5
  - schema:
      required: [criteria]
      properties:
        criteria:
          minItems: 1
  - schema:
      properties:
        size:
          enum: [s, m, l]
  - schema:
      required: [rank]
    # Only items in these states.
    in: [backlog]
    code: not-ranked
    message: set a rank before it is ready
```

- Each entry is `{schema, in?, code?, message?}`.
- Every property the schema names and every `required` name is a declared part or a system field (else `undeclared-part`).
- The first failing keyword decides. Default codes by keyword:

| Keyword | Code |
|---|---|
| `minItems`, `minLength`, `minimum`, `exclusiveMinimum`, `minProperties` | `too-few-<part>` |
| The `max` counterparts | `too-many-<part>` |
| `required` | `missing-<part>` |
| `pattern` | `<part>-pattern` |
| `enum`, `const` | `<part>-not-allowed` |
| `uniqueItems` | `<part>-not-unique` |
| any other | `invalid-part` |
| Links | `too-many-links-<kind>`, `link-source-type`, `link-target-type`, `link-cycle` |

- Message: `message`, else the part's `aw-message` for the failing keyword, else worded from the keyword and the part title.
- `pattern` matches anywhere unless anchored. An unanchored one loads with a `pattern-unanchored` warning. A pattern that runs past the library time limit is `pattern-timeout`.
- Part keywords constrain every type ([Parts](#parts)):
  - `aw-key` and `aw-unique: [<prop>...]`: no two entries share the value (`<part>-not-unique`).
  - `aw-unique-across: type`: no two items of the type hold the same value (`<part>-not-unique`).
- The same checker runs as the `holds` guard on a move. Each named part is required.
- `facets:` and the `facet` guard are `unsupported`. `scripts/convert-workflow.ps1` converts `min` and `max` to `holds`.

## Path sets

`path-sets:` at the root names glob lists.

```yaml
path-sets:
  docs: ["docs/**/*.md", "*.md"]
```

- Guards judge the item's declared `scope`, not the diff. The type names that part with `file-scope`.
- Each scope glob is tested as a literal path, so name extensions as well as folders.
- `scope-within: [docs]` holds when the scope is non-empty and every glob is inside the set.
- `scope-outside` is its exact negation (an empty scope is outside).
- An undeclared name fails load (`unknown-path-set`).

```yaml actions
submitted:
  uses: leave
  roles: dev
  to: in-review
  if:
    scope-outside: [docs]
submitted-light:
  uses: leave
  roles: dev
  to: merging
  if:
    scope-within: [docs]
```

### Scope at creation

A type with `file-scope: scope` can set the scope in its `create.do` with `part-set` on the scope part.

- `value` is a list or one glob. `$output.scope` passes the creator's `scope` list (the creator must submit it). A fixed default is a single glob.
- The create's schema binds `scope: null` so the command writes it.
- A `part-set` on a `file-scope` part checks each glob. An invalid glob fails with `invalid-scope`.

```yaml
types:
  task:
    file-scope: scope
    root:
      id-prefix: TASK-
    create:
      roles: human
      output:
        schema: schemas/task-create.json
        bind:
          scope: null
      do:
        - command: part-set
          with:
            part: scope
            value: "$output.scope"
```

### Scope at submit

A client with no edit hook is held to the scope when it submits.

- `scope-offenders` (built in) takes `paths`, a list or newline-separated text.
- It refuses the move with `out-of-scope-files`, naming every path that matches no scope glob, in one pass.
- No paths passes. An empty scope makes every path an offender.
- Feed it the files the branch changed: the catalog command `changed-files` (input `base`; see `docs/command-examples.md`) prints them, and `as: changed` keeps them as `$changed`.
- It is a `before` step because only a failed step stops the move.

```yaml actions
submitted:
  uses: leave
  roles: dev
  to: in-review
  before:
    - command: changed-files
      with:
        base: main
      as: changed
    - command: scope-offenders
      with:
        paths: "$changed"
```

`changed-files` sees committed changes only (`<base>...HEAD`). Uncommitted edits are not checked.

- The base is the YAML literal `base: main` on the sample's `submitted` steps. It is never agent input, and the `base` input refuses a value starting with `-`.
- `changed-files` runs `git diff --name-only --no-renames refs/heads/<base>...HEAD`: the files changed since the task branch forked from `main`. Claim history does not matter, so a re-claim cannot empty it.
- `--no-renames` lists both paths of a move, so moving an out-of-scope file into scope still names the old path.
- A local `main` ref must exist in the task worktree's repository. Without it `changed-files` fails and the submit is refused (fail closed).
- Tasks that share one worktree and branch, with earlier tasks not yet landed on `main`, see those tasks' files in the diff and are refused for them. Give each task its own branch, or a scope that covers the earlier tasks' files.

#### Own changes of a task that builds on siblings

A task that holds other tasks' code (from a sibling branch or the story branch) would have those files listed by `changed-files` too. The sample task submits (`submitted`, `submitted-light`) use `task-changed-files` instead:

```yaml actions
submitted:
  uses: leave
  roles: dev
  to: in-review
  before:
    - {command: task-changed-files, with: {base: main, story: "agents/worktrees/{item.parent}"}, as: changed}
    - {command: scope-offenders, with: {paths: "$changed"}}
```

- When the `story` branch exists, own changes are the files that differ between `HEAD` and what the task inherited: the merge of its merge bases with `main` and with the story branch. `main...HEAD` and `depends-on` are not used, so a dependency missing from the story branch has its files listed as the task's own. An edit made on both `main` and the story branch and later reverted on `main` is also listed as own.
- Without a story branch, own changes are the `main...HEAD` files that also differ from each `depends-on` sibling branch (`<dep>...HEAD`, measured from the sibling commit the task actually contains). A file the task edits again after taking it from a sibling is still its own.
- The command passes `{links.depends-on.branch}` to `scripts/task-changed-files.ps1`, which runs from the main checkout, so a task cannot edit its own gate. Only `depends-on` targets are subtracted: a merged branch that is not a dependency stays the task's own.
- A dependency branch that no longer exists is skipped, so its files count as the task's own (fail closed). A git error or an invalid branch name refuses the submit.
- A task with no `depends-on` gets the same set as `changed-files`.
- Quick-fix submit and landing and the finding fix paths keep `changed-files`: a landing must see everything it merges.
- The scope check (both `changed-files` and `task-changed-files`) guards against agent mistakes, not deliberate bypass. An agent with git access can move a local ref, such as a sibling branch (`git branch task/T1 HEAD`) or `main`, so that its out-of-scope edits drop out of the file list. Code review still sees the full diff. Pinning sibling tips and the base ref is tracked in AGENTWF-US-477.

### Paths within a path set

`paths-within` (built in) is `scope-offenders` against a named path set instead of the item's scope. It takes `paths` (a list or newline-separated text) and `set` (one or more names declared under `path-sets`, comma-separated: their union applies). It refuses the move with `out-of-scope-files` naming every path outside the set, and with `no-files` when there are no paths. An undeclared set is a load error (`unknown-path-set`). It reads no item scope, so it fits items without a file scope.

```yaml actions
fixed-light:
  uses: leave
  roles: dev
  to: in-review
  before:
    - {command: changed-files, with: {base: main}, as: changed}
    - {command: paths-within, with: {paths: "$changed", set: docs}}
```

## Round limit

`iterations` caps how often an item re-enters a state.

```yaml actions
changes-requested:
  uses: leave
  roles: reviewer
  to: backlog
  if:
    iterations:
      of: in-review
      fewer-than: 3
      reset-on: [needs-human]
escalated:
  uses: leave
  roles: reviewer
  to: needs-human
  if:
    iterations:
      of: in-review
      at-least: 3
      reset-on: [needs-human]
```

- `iterations` counts entries into `of` from the item's history. Self loops and returns do not count.
- `reset-on` restarts the count after the latest entry into a listed state, so a human reopening an escalated item restarts the cap.
- Three entries means two bounces: the third review sees `at-least: 3` and escalates.
- The count is per state.

An item's `initial` state is not an entry until the item moves back into it. When the review state is the initial state, count the state a send-back leads to instead.

## Parts

`parts:` at the root maps a name to a JSON Schema (draft 2020-12). Every field the workflow writes is a declared part: the parts move schemas bind, child-entry fields, effect `set` keys and `set-field` names, and the parts `part-add` and `part-set` write. A part is any JSON Schema.

```yaml
label: title
parts:
  title:
    type: string
    pattern: "\\S"
    title: Title
  estimate:
    type: number
    minimum: 0
  tags:
    type: array
    items:
      type: string
    uniqueItems: true
    aw-edit:
      replace: set
      append: union
  depends-on:
    type: array
    items:
      type: string
    aw-link: depends-on
  criteria:
    title: Acceptance Criteria
    type: array
    items:
      type: object
      additionalProperties: false
      required: [id, text]
      properties:
        id:
          type: string
          pattern: "^AC[1-9][0-9]*$"
        text:
          type: string
          pattern: "\\S"
    aw-key: id
    aw-mint:
      key: id
      prefix: AC
      shorthand: text
    aw-edit:
      replace: set
      append: concat
      patch:
        upsert-by: id
        existing: true
types:
  task:
    parts:
      # Refines the root schema for tasks (allOf).
      estimate:
        maximum: 13
```

- Beside the draft keywords, a part's root may carry the `aw-` [part keywords](#part-keywords).
- A string with `contentMediaType` is a section. An array of objects with `aw-key` and one other string property is a list, one `{<key>}: {<other>}` line per entry. Anything else is inline. A store that lays parts out (Obsidian) puts sections and lists in the body under their heading: `title`, else the part name.
- Engine fields are never parts (`invalid-value`): `id`, `state`, `status`, `token`, `type`, `parent`, `blocked-by`, `priority`, `claimed-by`, `lease-expires`, `assignee`, `return-to`, `log`, `activities`, `origin-op`, `created-by`, `created-at`, `minted`. Writing them needs no declaration, except `created-at`: the engine stamps it (unix milliseconds) once when it creates an item, and a workflow or action that writes it is refused (`invalid-value`).
- `label: <part>`: the part that names an item. A declared part with `type: string`.
- `types.<t>.parts: {<part>: <schema>}`: refines a declared part for that type, combined with the root schema by `allOf`. Draft keywords only. An undeclared name is `undeclared-part`.
- Load: a write to an undeclared name is `undeclared-part`. A literal effect `set` value that does not fit its part is `invalid-value`.
- Run time: every field a submit writes is checked against its part (refined by the item's type). An undeclared name (such as an extra child-entry field) is `undeclared-part`. A value that does not fit is `invalid-part`, each problem as `$.<part>.<path>: <reason>`, and nothing is written.
- Read in JsonLogic as `{var: item.<name>}`. Filter with `query_work_items fields: {team: platform}`.
- Editor completion: [`schemas/agentworkflow-workflow.schema.json`](../schemas/agentworkflow-workflow.schema.json) (also in the package and the plugin).
- `scripts/convert-workflow.ps1 <workflow.yaml>` adds the parts a workflow file writes. Running it again changes nothing.

### Part keywords

Valid only at a part's root. Any other `aw-` keyword, or one below the root, fails load (`invalid-value`).

| Keyword | Value and meaning |
|---|---|
| `aw-key` | `<prop>`: entries of an array of objects are identified by that property. |
| `aw-mint` | `{key, prefix, shorthand?}`: an entry without a key gets `<prefix><n>`. With `shorthand`, a string `s` is `{<shorthand>: s}`. `n` is above every number the part holds, the input names, or the engine-owned `minted` map (part to highest `n` ever held) records, so a dropped id is never reissued. A strict `replace-by` also accepts a key at or below that high-water that is not current (a removed id restored); above it the key was never held and is `unknown-id`. An item stored before `minted` existed falls back to the held ids. |
| `aw-edit` | `{<mode>: <operator>}`: the edit modes the part offers. Operators: `set`, `concat`, `union`, `{upsert-by: <prop>, existing?}`, `{replace-by: <prop>, existing?}`. Absent: `{replace: set}`. |
| `aw-link` | `<kind>`: the values are ids of items linked by that kind. |
| `aw-history` | `true`: the log entry of a move that changes the part records the change (added and removed entries for a list, the new value otherwise). |
| `aw-unique` | `[<prop>...]`: within one item, no two entries of an array of objects share a value of any of these properties. |
| `aw-unique-across` | `type`: no two items of the same type hold the same value of this part. |
| `aw-message` | `{<keyword>: <text>}`: the violation message when that JSON Schema keyword fails on this part ([Constraints](#constraints)). |

A property named by `aw-key`, `aw-mint`, `upsert-by` or `replace-by` must be in `items.properties`.

The rest appear here (`aw-key`, `aw-mint`, `aw-edit` and `aw-link` are in the example above).

```yaml
parts:
  tags:
    type: array
    items:
      type: string
    maxItems: 5
    aw-history: true
    aw-message:
      maxItems: at most five tags
  reference:
    type: string
    aw-unique-across: type
  steps:
    type: array
    items:
      type: object
      properties:
        name:
          type: string
        run:
          type: string
    aw-unique: [name]
```

## Effects

`effects:` on an action write to other items in the same plan.

```yaml action
roles: human
to: done
effects:
  - target: children
    types: [task]
    states: backlog
    set:
      priority:
        if:
          - "==":
              - var: target.priority
              - null
          - 2
          - var: target.priority
  - target: related
    relation: required-by
    record:
      kind: dev-note
      outcome: upstream-done
      note: the blocker finished
```

Each entry needs `target` and at least one of `set`, `record` or `fire`:

| Key | Meaning |
|---|---|
| `target` | `self`, `children`, `siblings`, `parent` or `related`. |
| `relation` | A link name. Required with `target: related` and valid only there: items the firing item links to by that relation, plus items linking to it. |
| `types` | Only targets of these item types. |
| `states` | Only targets in these states (a state selector). |
| `set` | Writes `assignee`, `priority` or a declared part (never `status`). A scalar is a literal. An object is JsonLogic (below). |
| `fire` | A trigger: runs the target's own `roles: system` action for it. Each selected state needs one, else load fails (`no-fire-route`). Release leases in that action (`do: [lease-release]`). An effect never touches a lease. |
| `record` | `{kind, outcome, note?}`: adds an activity to the target, ref the firing item's id. A re-fire adds nothing while an open record of that kind and ref stands. |
| `named` | An output field declared by `output: {ids: <name>}`. Only targets in the submitted list (each must be a child) are touched. |

```yaml action
roles: human
to: done
# Submit output: {"obsolete": ["PROJ-044-T1", "PROJ-044-T3"]} ends only those tasks.
output:
  ids: obsolete
effects:
  - target: children
    types: [task]
    states:
      class: non-terminal
    named: obsolete
    fire: obsoleted
```

### JsonLogic in `set`

- Operators: `var`, `if`, `==`, `!=`, `===`, `!==`, `<`, `<=`, `>`, `>=`, `and`, `or`.
- `==` is null-strict. Strings order ordinal.
- `var` takes `[path, default]`.
- Roots: `item`, `target`, `parent`, `children`, `siblings` (each `{id, type, state, assignee, priority, parent}`), `output`.

### Actor

- An effect-driven move runs as role `system`. Its history entry names the actor whose action caused it (`role: system`, `actor: <causing actor>`), also through nested effects, `emit-to` and `emit-to-parent` events and `child-settled` rollups.
- The engine carries it as the event key `caused-by`, a reserved `as:` name. `$actor` stays unset on these routes.

## Commands

`before: [...]` and `after: [...]` run catalog commands around a move.

| Key | Runs | On failure |
|---|---|---|
| `before` | Before the move is committed. Also works on a claim. | Refuses the move. |
| `after` | Once the move is committed. | Goes to `unfired`. Never rolls back. |

- An entry is a bare catalog name or `{command: <name>, with: {<input>: <template>}, as: <name>}`; an `after` entry may add `fire: <trigger>`.
- `as` keeps the command's result (a catalog command's trimmed stdout) for later steps in the same action: `with: {paths: "$changed"}`. A name is lowercase letters, digits and `-`, and not `output`, `actor` or `trigger`.
- Commands live in the catalog YAML (`Commands:Path`, or `--commands` for `validate-workflow`), which is the allowlist. An unknown command or input fails load (`unknown-command`).
- Commands re-run on retry. Make them idempotent.
- `fire: <trigger>` on an `after` entry turns the command's stdout into a follow-up move. When the command succeeds with non-blank stdout, the engine parses it as one JSON object and submits it as `<trigger>` on the same item, as role `system`, once the move has committed. Blank stdout files nothing.
  - The landing state needs a `roles: system` action for the trigger, else load fails (`no-fire-route`). `fire` on `before`, `do` or `if` is `unsupported`.
  - A command that fails, stdout that is not one JSON object (`after-fire-output`) or a refused follow-up goes to `unfired`. The committed move stays.
  - The history entry of the follow-up names role `system` and the actor whose move ran the step.
  - Example: `after: [{command: clean-task-worktrees, fire: cleanup-skipped}]` on a move to `done`, with `cleanup-skipped: {roles: system, output: {schema: schemas/report-issue.json, children: {items: {types: [flag]}}}}` in `done`. The script prints a `report-issue` object, and the engine files its flags under the item.

```yaml actions
submitted:
  uses: leave
  roles: dev
  to: in-review
  before: [lint, run-tests]
approved:
  uses: leave
  roles: reviewer
  to: done
  before:
    - command: merge-branch
      with:
        ref: "{branch}"
  after: [remove-worktree]
```

### Catalog

```yaml catalog
commands:
  merge-branch:
    executable:
      name: git
      args:
        - -C
        - "{repo}"
        - merge
        - --no-ff
        - if: message
          args: [-m, "{message}"]
        - unless: message
          args: [--no-edit]
        - "{ref}"
    inputs:
      # A bare pattern is required.
      ref: "(?!-)[A-Za-z0-9][A-Za-z0-9/_.-]*"
      message:
        pattern: "(?!-)[A-Za-z0-9._:,()/-]{1,120}"
        required: false
    env:
      - PATH
      - HOME
      - GIT_TERMINAL_PROMPT: "0"
    timeout: 2m
```

Catalog keys:

- `executable`: a name, or `{name, args}`. Never a shell. `args` is ordered. Groups are `{if: input, args}`, `{unless: input, args}`, `{if: {input: x, equals: v}, args}`.
- `inputs`: a bare pattern is required. `{pattern, required: false, default}` is optional. A value must match fully and not start with `-`. An unknown `{placeholder}` in args fails the catalog parse.
- `env`: only these variables reach the child. `NAME` passes through, `NAME: value` is a literal, `NAME: {from: SERVER_VAR}` remaps and is skipped when unset.
- `timeout` (`30s`, `2m`, `1h`; default `2m`), `max-output` (default 65536 bytes, else `output-too-large`), `working-directory` (template).
- `description`: text for people, optional. A workflow export lists it under `steps`; running the command ignores it. Blank text fails the catalog parse.
- `refusal-code: <kebab-case>`: the code a refusal carries when the command is an `if` guard that comes out false. Required for a catalog command named in an `if` (`missing-refusal-code`).
- `read-only: true` (default false): see [Dry runs and guards](#dry-runs-and-guards).
- `unless`, `expect-output`, `reject-output`, `report-lines`: see below.

#### `unless`

- `unless: {exists: "<path template>"}` skips the command when the path exists. `unless: {succeeds: <command name>}` skips it when the named probe exits 0. Exactly one of the two.
- The probe must be `read-only: true`, take no required input, not use `{output.<key>}`, and not be the command itself or probe another command. It runs with the caller's standard variables and no inputs.
- A non-zero exit or an `expect-output` miss runs the command. Any other probe failure fails the command.

#### `expect-output`

- Optional .NET `<regex>`, searched anywhere in stdout, case-sensitive unless it starts with `(?i)`. A command that exits 0 fails `command-failed` unless it is found. Stderr is not searched.
- A match over 2 s counts as no match. An invalid or blank pattern fails the catalog parse.
- An `unless: {succeeds}` probe that fails this check runs the command.

#### `reject-output`

- Optional `{pattern: <regex>, message: <text>}`. A command whose stdout matches fails `command-failed` whatever its exit code. Stderr is not searched.
- The check runs before the exit-code check, so its message leads: `'<name>' exited with code <n> but its output matches reject-output: <message> Found: <matched text, joined "; ", last 1 KiB>`.
- Same regex rules as `expect-output`. A match over 2 s fails the command. A blank message or an unknown key fails the catalog parse. Output over `max-output` is still `output-too-large`.

#### `report-lines`

- Optional `<regex>`. When the command fails `command-failed` (non-zero exit or `expect-output` miss) or `output-too-large`, the message ends with ` matched: <line> | <line> ...`: the first 20 lines of stdout then stderr that match, each cut to 300 characters. Nothing is added when no line matches.
- Same regex rules as `expect-output`. Use `(?m)` and `^`/`$` to anchor on a line.

### Run failure codes

A failure writes nothing.

| Code | Detail |
|---|---|
| `command-failed` | Stderr and stdout, last 1 KiB each. For an `expect-output` miss, stdout only. A `reject-output` match leads with its message. `report-lines` appends the matching lines. |
| `spawn-failed` | The process did not start. |
| `command-timeout` | The command ran past `timeout`. |

### Variables

| Variable | Value |
|---|---|
| `{item.id}`, `{item.type}`, `{item.state}`, `{item.parent}` | Item fields. |
| `{actor}` | The caller. |
| `{branch}`, `{repo}` | Branch and repository. |
| `{worktree}` | Worktree. Needs `Worktree:RepoRoot` (also `{repo}`). |
| `{item.parent.branch}`, `{item.parent.worktree}` | Branch and tree of the item's parent, which a child task shares. The command fails when the item has no parent. |
| `{links.<kind>.branch}` | Branches of the item's stored relation targets of that kind, comma-joined in stored order, as one argument; an empty string when it has none. Needs `Worktree:RepoRoot`. Not expanded in `hint`. |
| `{output.<key>}` | A key of the submit output. |
| `{field.<name>}` | A scalar field of the item, such as one `set-field` wrote. |
| inputs | The command's own inputs. |

Values are never re-expanded.

### Dry runs and guards

`read-only: true` (default false) marks a command that changes nothing outside its own process (a lint, build, test or `rev-parse`). Any other command is assumed to have side effects.

- A dry run (`submit` `dryRun`, `claim_next` candidate previews) runs only read-only commands in `before` and `do`. A real submit or claim runs every command.
- Each skipped `before` command is a `before-skipped` warning and its veto is not checked. Each skipped `do` command is a `do-skipped` warning.
- A later input, `if` or step that needs a value captured with `as:` from a skipped command is skipped and warned too.
- A candidate whose `before` fails is skipped by `claim_next` and reported as a `claim-skipped` warning on the claim that wins.
- A guard (`if`, action-level or per call, including a link's `if`) may only name a `read-only: true` command. A catalog command without it fails load (`if-side-effects`, naming the action, the guard and the command), so a preview or claim never runs a side-effecting guard.
- A command source other than the catalog must set `CommandSpec.SideEffects`. An architecture test checks it.

## Errors

Load errors name the YAML path.

| Code | Cause and fix |
|---|---|
| `invalid-value` | Wrong shape or value at the path. The message says what is expected. |
| `unsupported` | Key the loader does not accept, or renamed (the message names the new key). |
| `missing-key` | Required key absent (`roles`, `sources`, `targets`, `initial`, ...). |
| `unknown-key` | Misspelled key. The valid keys are listed. |
| `unknown-state`, `unknown-type`, `unknown-action`, `unknown-template`, `unknown-link`, `unknown-role-set`, `unknown-path-set`, `unknown-command` | A name used but not declared. Declare it or fix the spelling. |
| `undeclared-part` | A write (output, effect `set`, `set-field`, a part command), a constraint, a guard, `file-scope`, `review.covers`, `label` or type refinement names no declared part. Declare it under `parts:`. |
| `duplicate-name` | Two entries share a name. |
| `release-output` | A `release` action declares `output:`. Remove it. |
| `lease-leak` | A claimed state has no action that leaves it with `do: [lease-release]` (or `on: lease-expired`). |
| `missing-holder-guard` | A claimer's action leaving a claimed state lacks `if: {lease-claimed-by: true}`. Use `uses: leave`. |
| `terminal-exit` | A shared rule or action would move out of a terminal state. |
| `no-fire-route` | An effect `fire` names a trigger with no `roles: system` action in a selected state. |
| `part-unplaceable` | A section or list part whose title is not one trimmed line, a list part whose entries cannot be written as one line, or two section or list parts with one title. |
| `pattern-unanchored` | Warning, not a refusal: a `pattern` without `^...$` matches anywhere in the value. |
| `part-unhinted` | Warning (Obsidian store only, from `validate-workflow --Store:Kind obsidian` and at startup): a part that is no scalar, list of scalars, section or list (such as an object), so the note keeps it as YAML in its properties. |

### Run time codes

| Code | Cause and fix |
|---|---|
| `cascade-limit` | Raise `cascade.max-steps` or cut the chain. |
| `no-origin` | `to: return` with no history. |
| `link-unsatisfied` | Claim blocked by a dependency. |
| `invalid-key`, `duplicate-key`, `invalid-edit`, `unknown-id` | A bad child key, a repeated key or edit key, or an unknown entry id. |
| `pattern-timeout` | A `holds` pattern ran past the time limit. |

The constraint codes are in [Constraints](#constraints).
