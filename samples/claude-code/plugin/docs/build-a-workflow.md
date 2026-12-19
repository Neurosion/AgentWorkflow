# Build a workflow

For a person or an agent designing a workflow for a real process. Every key in full: [workflow reference](workflow-reference.md). Words: [glossary](glossary.md).

A workflow is one YAML file.

- Indents (spaces, never tabs) show what belongs to what.
- `#` starts a comment.

## Validate

```sh
aw validate-workflow --file my.workflow.yaml [--commands commands.yaml] [--repo-root /abs/repo]
```

- Needs no server, store, token or env. Loads as the server does, so a passing file loads there.
- Prints `OK my.workflow.yaml` and exits 0, or one line per problem, `<code>: <yaml path>: <message>`, then a count, and exits 1. Codes and fixes: [reference Errors](workflow-reference.md#errors).
- A workflow that names a command (`before`, `after`) fails unless `--commands` points at the catalog. `--repo-root` is needed only if validation reports a missing repo root for `{repo}` or `{worktree}`.
- An output schema with no `description`, or a free-text string with no `enum`, `pattern` or `maxLength`, prints a `warning output-schema-lint` line and still passes. Agents read these schemas as the output shape, so fix them.
- Draw it: `aw diagram --file my.workflow.yaml [--type t] [--detail summary|full] [--layout grouped|split]` prints Mermaid. On a running server: `get_workflow(view=diagram)`.
- Export it: `aw export-workflow --file my.workflow.yaml [--out my.workflow.json] [--commands commands.yaml] [--repo-root /abs/repo]` writes the loaded workflow as one JSON file for viewers and doc tools. Same load as `validate-workflow`, so a workflow that names catalog commands needs `--commands`. Format and output path rules: [workflow export](https://github.com/Neurosion/AgentWorkflow/blob/main/docs/workflow-export.md).

## Procedure

1. Interview: item types, states, who moves items, what each move needs or produces, where work waits on a human, what is reviewed. Use the user's names. Import nothing from a sample.
2. Table: one row per move. Agree it before writing YAML.

   | Type | From state | Action | Role | To state | Requires (guard) | Produces (output) |
   |---|---|---|---|---|---|---|

3. Draft the YAML from the steps below, adding only keys the table needs. Look keys up in the reference.
4. Validate until `OK`, then diagram it and confirm the shape with the user.
5. Dry run on a scratch store: one happy path and one refused path through the real server.

## Steps

Each step adds to the same file. A finished example: `samples/default.workflow.yaml`; one sample per feature: `samples/features/`.

Rules that hold throughout:

- Use only the roles the user named. One role may both claim and review, so do not add a role unasked.
- Every action needs [`roles`](workflow-reference.md#actions).
- A state with no action that moves out is terminal and needs nothing declared.
- At least one state needs [`satisfies-dependencies: true`](workflow-reference.md#states).
- A move changes the state and nothing else.
- Leases are explicit. A claim has [`lease`](workflow-reference.md#leases). Every way out of a claimed state checks [`lease-claimed-by`](workflow-reference.md#guards) and runs [`lease-release`](workflow-reference.md#leases).
- A bare action name (`cancelled:`) is the top-level template as is. `claim: {roles: dev}` inherits the template's `lease`.
- A state you claim in place needs its own exits, each [`uses: leave`](workflow-reference.md#templates).
- A human-only state with no claim needs no `lease-release`.

### 1. Roles, a type, states

```yaml
id: my-team
roles:
  - dev
  - human
types:
  story:
    initial: open
    states:
      open:
        actions:
          finish:
            roles: dev
            to: done
      done:
        satisfies-dependencies: true
```

<details>
<summary>Whole file after step 1</summary>

```yaml
id: my-team
roles:
  - dev
  - human
types:
  story:
    initial: open
    states:
      open:
        actions:
          finish:
            roles: dev
            to: done
      done:
        satisfies-dependencies: true
```

</details>

### 2. Actions and a shared rule

- A move the file does not list is refused. Here there is no move from `in-progress` to `done`, so no one skips the review.
- A top-level `actions:` entry is a template.
- `shared` adds a template to every non-terminal state.

```yaml
actions:
  cancelled:
    roles: human
    to: cancelled
types:
  story:
    shared:
      - in: non-terminal
        actions:
          cancelled:
    states:
      open:
        actions:
          start:
            roles: dev
            to: in-progress
      in-progress:
        actions:
          submitted:
            roles: dev
            to: in-review
      in-review:
        actions:
          approved:
            roles: human
            to: done
          changes-requested:
            roles: human
            to: open
      cancelled:
```

<details>
<summary>Whole file after step 2</summary>

```yaml
id: my-team
roles:
  - dev
  - human
actions:
  cancelled:
    roles: human
    to: cancelled
types:
  story:
    initial: open
    shared:
      - in: non-terminal
        actions:
          cancelled:
    states:
      open:
        actions:
          start:
            roles: dev
            to: in-progress
      in-progress:
        actions:
          submitted:
            roles: dev
            to: in-review
      in-review:
        actions:
          approved:
            roles: human
            to: done
          changes-requested:
            roles: human
            to: open
      done:
        satisfies-dependencies: true
      cancelled:
```

</details>

### 3. A claim, a lease, an expiry

Without a claim, two agents can work one story. Add the `leave` template (holder only, frees the lease) and a lease on `start`.

- `lease: PT2H` is a 2-hour lease. `PT2H` is an ISO 8601 duration: `PT30M` is 30 minutes, `PT1H` one hour.
- `lease: true` uses the default (1 hour).

```yaml
actions:
  cancelled:
    roles: human
    to: cancelled
    do: [lease-release]    # a human holds no lease, so no holder check
  leave:
    if:
      lease-claimed-by: true
    do: [lease-release]
# in states:
      open:
        actions:
          start:
            roles: dev
            to: in-progress
            lease: PT2H
      in-progress:
        actions:
          submitted:
            uses: leave
            roles: dev
            to: in-review
          release:             # the holder gives the claim back
            uses: leave
            roles: dev
            to: open
          expire:              # abandoned work returns
            roles: system
            on: lease-expired
            to: open
            do: [lease-release]
```

<details>
<summary>Whole file after step 3</summary>

```yaml
id: my-team
roles:
  - dev
  - human
actions:
  cancelled:
    roles: human
    to: cancelled
    do: [lease-release]    # a human holds no lease, so no holder check
  leave:
    if:
      lease-claimed-by: true
    do: [lease-release]
types:
  story:
    initial: open
    shared:
      - in: non-terminal
        actions:
          cancelled:
    states:
      open:
        actions:
          start:
            roles: dev
            to: in-progress
            lease: PT2H
      in-progress:
        actions:
          submitted:
            uses: leave
            roles: dev
            to: in-review
          release:             # the holder gives the claim back
            uses: leave
            roles: dev
            to: open
          expire:              # abandoned work returns
            roles: system
            on: lease-expired
            to: open
            do: [lease-release]
      in-review:
        actions:
          approved:
            roles: human
            to: done
          changes-requested:
            roles: human
            to: open
      done:
        satisfies-dependencies: true
      cancelled:
```

</details>

### 4. A review with a round limit

A `reviewer` role claims the story where it stands (a claim with no `to`), then approves or sends it back.

- `iterations` counts entries into a state. The review is entered once per round.
- `fewer-than: 3` allows two send-backs. `at-least: 3` opens the escalation to a human.
- `reset-on` restarts the count when the human reopens the story.
- Every state named in `of` or `reset-on` must exist.
- If the process names no reviewer, ask which role reviews.

```yaml
actions:
  claim:
    lease: true
# in-review:
        actions:
          claim:
            roles: reviewer
          approved:
            uses: leave
            roles: reviewer
            to: done
          changes-requested:
            uses: leave
            roles: reviewer
            to: open
            if:
              iterations:
                of: in-review
                fewer-than: 3
                reset-on: [stuck]
          escalated:
            uses: leave
            roles: reviewer
            to: stuck
            if:
              iterations:
                of: in-review
                at-least: 3
                reset-on: [stuck]
      stuck:
        actions:
          approved:
            roles: human
            to: done
          changes-requested:
            roles: human
            to: open
```

Written findings, each fixed before approval: [reference Output](workflow-reference.md#output) and `samples/features/17-review-and-findings.workflow.yaml`.

<details>
<summary>Whole file after step 4</summary>

```yaml
id: my-team
roles:
  - dev
  - reviewer
  - human
actions:
  claim:
    lease: true
  cancelled:
    roles: human
    to: cancelled
    do: [lease-release]    # a human holds no lease, so no holder check
  leave:
    if:
      lease-claimed-by: true
    do: [lease-release]
types:
  story:
    initial: open
    shared:
      - in: non-terminal
        actions:
          cancelled:
    states:
      open:
        actions:
          start:
            roles: dev
            to: in-progress
            lease: PT2H
      in-progress:
        actions:
          submitted:
            uses: leave
            roles: dev
            to: in-review
          release:             # the holder gives the claim back
            uses: leave
            roles: dev
            to: open
          expire:              # abandoned work returns
            roles: system
            on: lease-expired
            to: open
            do: [lease-release]
      in-review:
        actions:
          claim:
            roles: reviewer
          approved:
            uses: leave
            roles: reviewer
            to: done
          changes-requested:
            uses: leave
            roles: reviewer
            to: open
            if:
              iterations:
                of: in-review
                fewer-than: 3
                reset-on: [stuck]
          escalated:
            uses: leave
            roles: reviewer
            to: stuck
            if:
              iterations:
                of: in-review
                at-least: 3
                reset-on: [stuck]
      stuck:
        actions:
          approved:
            roles: human
            to: done
          changes-requested:
            roles: human
            to: open
      done:
        satisfies-dependencies: true
      cancelled:
```

</details>

### 5. Child items

- A submit files children with `output: {children: {items: {types: [task]}}}`.
- A system action with `on: child-settled` moves the parent when its `if: {children: ...}` holds.
- `min: 1` stops a story with no tasks advancing.
- A task claim with `parent-in` is claimable only while its story is in that state.

```yaml
# story, open:
          claim:                 # claim in place, to plan
            roles: dev
          planned:
            uses: leave
            roles: dev
            to: in-progress
            output:
              children:
                items:
                  types: [task]
# story, in-progress:
          tasks-done:
            roles: system
            on: child-settled
            to: in-review
            if:
              children:
                type: task
                all-in:
                  class: terminal
                min: 1
# task, open:
          start:
            roles: dev
            to: in-progress
            lease: PT2H
            if:
              parent-in: in-progress
```

<details>
<summary>Whole file after step 5</summary>

```yaml
id: my-team
roles:
  - dev
  - reviewer
  - human
actions:
  claim:
    lease: true
  cancelled:
    roles: human
    to: cancelled
    do: [lease-release]    # a human holds no lease, so no holder check
  leave:
    if:
      lease-claimed-by: true
    do: [lease-release]
types:
  story:
    initial: open
    shared:
      - in: non-terminal
        actions:
          cancelled:
    states:
      open:
        actions:
          claim:                 # claim in place, to plan
            roles: dev
          planned:
            uses: leave
            roles: dev
            to: in-progress
            output:
              children:
                items:
                  types: [task]
      in-progress:
        actions:
          tasks-done:
            roles: system
            on: child-settled
            to: in-review
            if:
              children:
                type: task
                all-in:
                  class: terminal
                min: 1
      in-review:
        actions:
          claim:
            roles: reviewer
          approved:
            uses: leave
            roles: reviewer
            to: done
          changes-requested:
            uses: leave
            roles: reviewer
            to: open
            if:
              iterations:
                of: in-review
                fewer-than: 3
                reset-on: [stuck]
          escalated:
            uses: leave
            roles: reviewer
            to: stuck
            if:
              iterations:
                of: in-review
                at-least: 3
                reset-on: [stuck]
      stuck:
        actions:
          approved:
            roles: human
            to: done
          changes-requested:
            roles: human
            to: open
      done:
        satisfies-dependencies: true
      cancelled:
  task:
    initial: open
    states:
      open:
        actions:
          start:
            roles: dev
            to: in-progress
            lease: PT2H
            if:
              parent-in: in-progress
      in-progress:
        actions:
          finished:
            uses: leave
            roles: dev
            to: done
          expire:
            roles: system
            on: lease-expired
            to: open
            do: [lease-release]
      done:
        satisfies-dependencies: true
```

</details>

### 6. Asking a human

- `ask` files a `decision` child and parks the item.
- A human `answer`s.
- `resume` returns the item to the state it left. The asker keeps its lease.
- Only `human` has `answer`, so agents cannot answer themselves.

```yaml
actions:
  ask:
    roles: claimers
    to: awaiting-decision
    if:
      lease-claimed-by: true
    output:
      children:
        items:
          types: [decision]
  resume:
    roles: system
    on: child-settled
    to: return
    if:
      children:
        type: decision
        all-in:
          class: terminal
        min: 1
# on each claimable state: `ask:`
# on a parking state: `awaiting-decision: {actions: {resume: }}`
# type decision: open, then answered (human `answer`; its schema property `answer` writes the answer part)
```

Every field a workflow writes is a declared part, a JSON Schema under `parts:`. Here: the child titles and the answer. See [reference Parts](workflow-reference.md#parts).

```yaml
label: title
parts:
  title:
    type: string
    pattern: "\\S"
    title: Title
  answer:
    type: string
    contentMediaType: text/markdown    # stored as the Answer section
    title: Answer
```

<details>
<summary>Whole file after step 6</summary>

```yaml
id: my-team
roles:
  - dev
  - reviewer
  - human
label: title
parts:
  title:
    type: string
    minLength: 1
    title: Title
  answer:
    type: string
    contentMediaType: text/markdown    # stored as the Answer section
    title: Answer
actions:
  claim:
    lease: true
  ask:
    roles: claimers
    to: awaiting-decision
    if:
      lease-claimed-by: true
    output:
      children:
        items:
          types: [decision]
  resume:
    roles: system
    on: child-settled
    to: return
    if:
      children:
        type: decision
        all-in:
          class: terminal
        min: 1
  cancelled:
    roles: human
    to: cancelled
    do: [lease-release]    # a human holds no lease, so no holder check
  leave:
    if:
      lease-claimed-by: true
    do: [lease-release]
types:
  story:
    initial: open
    shared:
      - in: non-terminal
        actions:
          cancelled:
    states:
      open:
        actions:
          claim:                 # claim in place, to plan
            roles: dev
          ask:
          planned:
            uses: leave
            roles: dev
            to: in-progress
            output:
              children:
                items:
                  types: [task]
      in-progress:
        actions:
          tasks-done:
            roles: system
            on: child-settled
            to: in-review
            if:
              children:
                type: task
                all-in:
                  class: terminal
                min: 1
      in-review:
        actions:
          claim:
            roles: reviewer
          ask:
          approved:
            uses: leave
            roles: reviewer
            to: done
          changes-requested:
            uses: leave
            roles: reviewer
            to: open
            if:
              iterations:
                of: in-review
                fewer-than: 3
                reset-on: [stuck]
          escalated:
            uses: leave
            roles: reviewer
            to: stuck
            if:
              iterations:
                of: in-review
                at-least: 3
                reset-on: [stuck]
      stuck:
        actions:
          approved:
            roles: human
            to: done
          changes-requested:
            roles: human
            to: open
      awaiting-decision:
        actions:
          resume:
      done:
        satisfies-dependencies: true
      cancelled:
  task:
    initial: open
    states:
      open:
        actions:
          start:
            roles: dev
            to: in-progress
            lease: PT2H
            if:
              parent-in: in-progress
      in-progress:
        actions:
          finished:
            uses: leave
            roles: dev
            to: done
          expire:
            roles: system
            on: lease-expired
            to: open
            do: [lease-release]
      done:
        satisfies-dependencies: true
  decision:
    initial: open
    states:
      open:
        actions:
          answer:
            roles: human
            to: answered
            output:
              schema: schemas/answer.json
      answered:
        satisfies-dependencies: true
```

The `answer` action reads its output shape from a file. Save it as `schemas/answer.json` beside the workflow file; steps 7 and 8 keep using it:

```json
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "type": "object",
  "additionalProperties": false,
  "required": ["answer"],
  "properties": {
    "answer": {
      "type": "string",
      "pattern": "\\S",
      "description": "The answer to the decision's question."
    }
  }
}
```

</details>

### 7. Dependencies

A claim waits until each target is in a `satisfies-dependencies` state.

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
```

<details>
<summary>Whole file after step 7</summary>

```yaml
id: my-team
roles:
  - dev
  - reviewer
  - human
label: title
parts:
  title:
    type: string
    minLength: 1
    title: Title
  answer:
    type: string
    contentMediaType: text/markdown    # stored as the Answer section
    title: Answer
actions:
  claim:
    lease: true
  ask:
    roles: claimers
    to: awaiting-decision
    if:
      lease-claimed-by: true
    output:
      children:
        items:
          types: [decision]
  resume:
    roles: system
    on: child-settled
    to: return
    if:
      children:
        type: decision
        all-in:
          class: terminal
        min: 1
  cancelled:
    roles: human
    to: cancelled
    do: [lease-release]    # a human holds no lease, so no holder check
  leave:
    if:
      lease-claimed-by: true
    do: [lease-release]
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
types:
  story:
    initial: open
    shared:
      - in: non-terminal
        actions:
          cancelled:
    states:
      open:
        actions:
          claim:                 # claim in place, to plan
            roles: dev
          ask:
          planned:
            uses: leave
            roles: dev
            to: in-progress
            output:
              children:
                items:
                  types: [task]
      in-progress:
        actions:
          tasks-done:
            roles: system
            on: child-settled
            to: in-review
            if:
              children:
                type: task
                all-in:
                  class: terminal
                min: 1
      in-review:
        actions:
          claim:
            roles: reviewer
          ask:
          approved:
            uses: leave
            roles: reviewer
            to: done
          changes-requested:
            uses: leave
            roles: reviewer
            to: open
            if:
              iterations:
                of: in-review
                fewer-than: 3
                reset-on: [stuck]
          escalated:
            uses: leave
            roles: reviewer
            to: stuck
            if:
              iterations:
                of: in-review
                at-least: 3
                reset-on: [stuck]
      stuck:
        actions:
          approved:
            roles: human
            to: done
          changes-requested:
            roles: human
            to: open
      awaiting-decision:
        actions:
          resume:
      done:
        satisfies-dependencies: true
      cancelled:
  task:
    initial: open
    states:
      open:
        actions:
          start:
            roles: dev
            to: in-progress
            lease: PT2H
            if:
              parent-in: in-progress
      in-progress:
        actions:
          finished:
            uses: leave
            roles: dev
            to: done
          expire:
            roles: system
            on: lease-expired
            to: open
            do: [lease-release]
      done:
        satisfies-dependencies: true
  decision:
    initial: open
    states:
      open:
        actions:
          answer:
            roles: human
            to: answered
            output:
              schema: schemas/answer.json
      answered:
        satisfies-dependencies: true
```

</details>

### 8. A command

| Step | Runs | On failure |
|---|---|---|
| `before` | Ahead of the move | The move is refused and nothing is written |
| `after` | Once the move happened | Reported, never rolled back |

The workflow names the command; the operator's catalog (`Commands:Path`) defines it. Validate with `--commands`.

```yaml
finished:
  uses: leave
  roles: dev
  to: done
  before:
    - command: merge-branch
      with:
        ref: "{branch}"
  after:
    - command: delete-branch
      with:
        ref: "{branch}"
```

- Mark a command `read-only: true` only if it changes nothing. Dry runs and claim previews skip every other command and warn.
- Catalog grammar: [reference Commands](workflow-reference.md#commands). Catalogs for tests, merges and PRs: `samples/commands.yaml`, `docs/command-examples.md` in the repository.

<details>
<summary>Whole file after step 8</summary>

```yaml
id: my-team
roles:
  - dev
  - reviewer
  - human
label: title
parts:
  title:
    type: string
    minLength: 1
    title: Title
  answer:
    type: string
    contentMediaType: text/markdown    # stored as the Answer section
    title: Answer
actions:
  claim:
    lease: true
  ask:
    roles: claimers
    to: awaiting-decision
    if:
      lease-claimed-by: true
    output:
      children:
        items:
          types: [decision]
  resume:
    roles: system
    on: child-settled
    to: return
    if:
      children:
        type: decision
        all-in:
          class: terminal
        min: 1
  cancelled:
    roles: human
    to: cancelled
    do: [lease-release]    # a human holds no lease, so no holder check
  leave:
    if:
      lease-claimed-by: true
    do: [lease-release]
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
types:
  story:
    initial: open
    shared:
      - in: non-terminal
        actions:
          cancelled:
    states:
      open:
        actions:
          claim:                 # claim in place, to plan
            roles: dev
          ask:
          planned:
            uses: leave
            roles: dev
            to: in-progress
            output:
              children:
                items:
                  types: [task]
      in-progress:
        actions:
          tasks-done:
            roles: system
            on: child-settled
            to: in-review
            if:
              children:
                type: task
                all-in:
                  class: terminal
                min: 1
      in-review:
        actions:
          claim:
            roles: reviewer
          ask:
          approved:
            uses: leave
            roles: reviewer
            to: done
          changes-requested:
            uses: leave
            roles: reviewer
            to: open
            if:
              iterations:
                of: in-review
                fewer-than: 3
                reset-on: [stuck]
          escalated:
            uses: leave
            roles: reviewer
            to: stuck
            if:
              iterations:
                of: in-review
                at-least: 3
                reset-on: [stuck]
      stuck:
        actions:
          approved:
            roles: human
            to: done
          changes-requested:
            roles: human
            to: open
      awaiting-decision:
        actions:
          resume:
      done:
        satisfies-dependencies: true
      cancelled:
  task:
    initial: open
    states:
      open:
        actions:
          start:
            roles: dev
            to: in-progress
            lease: PT2H
            if:
              parent-in: in-progress
      in-progress:
        actions:
          finished:
            uses: leave
            roles: dev
            to: done
            before:
              - command: merge-branch
                with:
                  ref: "{branch}"
            after:
              - command: delete-branch
                with:
                  ref: "{branch}"
          expire:
            roles: system
            on: lease-expired
            to: open
            do: [lease-release]
      done:
        satisfies-dependencies: true
  decision:
    initial: open
    states:
      open:
        actions:
          answer:
            roles: human
            to: answered
            output:
              schema: schemas/answer.json
      answered:
        satisfies-dependencies: true
```

</details>

## Common mistakes

| Mistake | Code | Fix |
|---|---|---|
| Misspelt key, tab instead of spaces, or a state in `to` never declared | `unknown-key`, `invalid-value`, `unknown-state` | Fix the spelling or declare the state. |
| Claimed state with no exit that releases the lease | `lease-leak` | `uses: leave`. |
| Exit that does not check the holder | `missing-holder-guard` | `uses: leave`. |
| Write to a field not under `parts:` | `undeclared-part` | Declare the part. |

- A claim with a `to` needs an `on: lease-expired` action in the target state, or abandoned work stays held.
- A gate (`children` guard) checks children that exist before the submit. A submit that files children cannot satisfy a gate on its own move. File children in one move, gate the next.
- `output.schema` paths are relative to the workflow file and stay inside its folder.
- `submit` needs an `output` object even when empty (`{}`).
- An effect `fire` needs a `roles: system` action with that trigger in every selected state.
- Unknown keys fail load. Use only keys from the reference.

### `with:` and `inputs:`

Both hand values to a command. They sit in different places.

| Key | Where | Values |
|---|---|---|
| `with:` | A command step of an action: `before` or `after` | May hold `{placeholders}` such as `{branch}`. The catalog fills them in for each move. |
| `inputs:` | A link's `if` check (step 7) | Fixed values given once for the link. A `{...}` stays literal text. |

Why: `with:` runs for one move, which has a branch and an output to fill in; `inputs:` runs for every item the link joins, so its values cannot depend on one move.

A `{placeholder}` the catalog does not know under `with:` fails validation as `unknown placeholder`. Under `inputs:` the text is passed as written: a `link:` input of `{branch}` is refused as a link kind that is not declared.

## Next

- One tested sample per feature, with a recipe table: [`samples/features/FEATURES.md`](https://github.com/Neurosion/AgentWorkflow/blob/main/samples/features/FEATURES.md).
- A realistic default, a PR flow and the command catalog: `samples/default.workflow.yaml`, `samples/pr-flow.workflow.yaml`, `samples/commands.yaml`.
- Run it: [getting started](getting-started.md).
