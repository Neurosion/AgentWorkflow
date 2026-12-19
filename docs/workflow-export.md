# Workflow export

`aw export-workflow` writes a loaded workflow as one JSON file: every type, state, move, part and role, in definition order. Viewers and doc generators read that file and need no YAML parser, no server and no source checkout.

The file is the workflow as the engine runs it, after template and `shared` expansion. It is not the YAML text: YAML comments are not exported.

## Command

```sh
aw export-workflow --file my.workflow.yaml [--out my.workflow.json] [--commands commands.yaml] [--repo-root /abs/repo]
```

- Loads the file as `aw validate-workflow` and `aw diagram` do. Needs no server, store, token or env.
- A workflow that names a catalog command (`before`, `after`) needs `--commands`, as `validate-workflow` does. `--repo-root` is needed only if loading reports a missing repo root for `{repo}` or `{worktree}`. No absolute path reaches the output.
- Success: exit 0, stdout one line `Wrote <full path>`. Lint warnings go to stderr as `warning <code> <yaml path>: <message>` and never fail the export.
- Failure: exit 1, no file written, an existing target left as it was. A load failure prints the same lines as `validate-workflow`, one per problem, then `N problem(s) in <file>.`. The other failures print one line: `--file` missing or not found, blank `--out`, `--out` equal to `--file`, missing output folder, write error.

### Output path

| Command | File written |
|---|---|
| `--out out/kanban.json` | `out/kanban.json`. A relative path resolves against the working directory. |
| `--file flows/my.workflow.yaml` | `flows/my.workflow.json`: beside the input, the `.yaml` or `.yml` extension (any case) replaced by `.json`. |
| `--file flows/my-flow` | `flows/my-flow.json`: `.json` appended. |

- An existing target is overwritten on success only. The text goes to a unique temp file in the target folder and moves over the target, so a failure leaves no partial file.
- The folder of `--out` must exist. The command does not create it: `export-workflow: folder '<dir>' does not exist.`
- `--out` that resolves to the `--file` path is refused. The comparison ignores case on Windows and macOS and respects it on Linux.

### Example

`my.workflow.yaml`:

```yaml
roles: [dev]
types:
  story:
    initial: open
    states:
      open:
        actions:
          go: {roles: dev, to: done}
      done: {}
```

```sh
aw export-workflow --file my.workflow.yaml
```

```text
Wrote /work/my.workflow.json
```

`my.workflow.json`:

```json
{
  "format": "agentworkflow.workflow-export",
  "formatVersion": 1,
  "workflow": {
    "id": "my"
  },
  "roles": [
    "dev"
  ],
  "parts": [],
  "types": [
    {
      "name": "story",
      "initial": "open",
      "fileScope": false,
      "states": [
        {
          "name": "open",
          "terminal": false,
          "moves": [
            {
              "trigger": "go",
              "to": "done",
              "roles": [
                "dev"
              ],
              "do": [
                {
                  "name": "transition",
                  "inputs": {
                    "to": "done"
                  }
                }
              ]
            }
          ]
        },
        {
          "name": "done",
          "terminal": true,
          "moves": []
        }
      ]
    }
  ]
}
```

A full export of the `kanban` sample (types, parts, create schema, claim, guards, event move) is the test fixture [`tests/fixtures/workflow-export/kanban.golden.json`](https://github.com/Neurosion/AgentWorkflow/blob/main/tests/fixtures/workflow-export/kanban.golden.json).

## Format

The contract is this page plus the JSON Schema [`schemas/agentworkflow-workflow-export.schema.json`](https://github.com/Neurosion/AgentWorkflow/blob/main/schemas/agentworkflow-workflow-export.schema.json) (draft 2020-12). Tests validate the export of every shipped sample against it.

### Versioning

- `format` is the constant `agentworkflow.workflow-export`. `formatVersion` is an integer, currently `1`.
- Adding an optional key keeps the version. Renaming or removing a key, or changing what a key means, bumps it.
- Consumers ignore unknown keys. The schema does not forbid them.

### Bytes and order

The same definition always gives the same bytes.

- UTF-8 without a byte order mark, `\n` newlines, 2-space indent, one trailing newline.
- No timestamp, no absolute path, no tool version.
- `<`, `>`, `&`, `'` and every non-ASCII character are written as `\uXXXX` escapes, so the file can sit inside an HTML page. Parsing the JSON returns the original text.
- Order follows the definition: `types` as written under `types:`, `states` as declared, `moves` in loaded action order, `parts` in declaration order. `roles` is sorted ordinal.
- A key whose value would be null, an empty string or an empty object is left out. `states` and `moves` are always present, so a terminal state has `"moves": []`.

### Document

| Key | Meaning |
|---|---|
| `format`, `formatVersion` | As above. |
| `workflow.id` | The display name: the YAML `id:`, else the file name up to the first `.` (`my.workflow.yaml` gives `my`). |
| `roles` | Every declared or action-named role except `system`, sorted ordinal, no duplicates. |
| `parts[]` | `name`; `title` and `description` copied from the part schema when present; `schema`, the whole part schema with `aw-` keywords (such as `aw-message`) kept. |
| `types[]` | One entry per item type, below. |

### Type

| Key | Meaning |
|---|---|
| `name`, `initial` | Type name; state a new item starts in. |
| `idPrefix` | Item id prefix, when the workflow sets one. |
| `fileScope` | `true` when items of this type carry a file scope. |
| `create` | Present when a role can create the type at top level: `roles` and `output` (the create schema and `binds`). |
| `partRefinements[]` | `{part, schema}`: the type's refinement of a part schema. |
| `states[]` | `{name, terminal, moves[], description?}` in declared order. `terminal` is `true` for a state items never leave. A state's `description` is the text the author wrote under `description:` on that state, when there is any. |
| `description` | The text the author wrote under `description:` on the type, when there is any. It is the last key of the type. |

### Move

| Key | Meaning |
|---|---|
| `trigger` | The name a caller passes to fire the move. |
| `on` | Only when the move answers an event other than a trigger call, such as `lease-expired`. A move run by the server carries `"roles": ["system"]`. |
| `to` | The target of the first `transition` step. Absent when the move stays in its state. A move with two `transition` steps shows the first here; `do` lists both in order. |
| `returns` | `true` for a move that returns to the state it came from. |
| `roles` | Roles allowed to fire the move, as loaded. |
| `claim` | Only on moves that take a lease: `lease` (duration, e.g. `7200s`) and `reads`. |
| `guards`, `before`, `do`, `after` | Steps as `[{name, inputs?}]`: the checks, the steps before and after the state change, and the steps of the change. `inputs` keeps placeholders such as `$actor` as written. |
| `output` | What the caller submits: `schema` (the output schema), `fields`, `binds` (`{property, part, mode}`) and `files` (item types the move files as children). |
| `description` | The text the author wrote under `description:` on the action, when there is any. |

A move shares the text of the action it comes from: the variants made by `as:`, the moves of a multi-event `on:` list and the `effect-fire` route of an action that is fired all carry that action's text. The move the engine adds to each state to run effects (`"trigger": "effect"`, `"on": "effect"`, role `system`) has no action in the definition, so it never has a `description`.

`claim.reads` is `[{role, parts?, parentParts?}]`: for each role that can fire the move, the parts that role reads of the item and of its parent after the claim. It appears on lease-taking moves only; no other state or move carries stage reads.

### Explanation text

All text the definition carries for people is exported:

- `workflow.id`.
- `parts[].title`, `parts[].description` and the whole `parts[].schema`, including `aw-message`.
- Every `title` and `description` inside `types[].create.output.schema`, `types[].partRefinements[].schema` and `moves[].output.schema`.

A type, a state and an action may carry `description:` text for people. The export puts it in `description` on the type, state and move, written exactly as the author wrote it. The key is last in each object and is left out when the author wrote no text. The text can hold any character, so a viewer escapes it before putting it in a page.

## Check an export

Any validator for JSON Schema draft 2020-12 accepts the file against `schemas/agentworkflow-workflow-export.schema.json`.

## See also

- [Workflow viewer](workflow-viewer.md): open an export in a browser, load it by address and share a view.
- [Build a workflow](build-a-workflow.md): validate, diagram and export while drafting.
- [CLI reference](cli-reference.md#export-workflow): usage line.
- [Workflow reference](workflow-reference.md): the YAML the export is built from.
