# Command examples

Transition `run` steps, one concern each. Catalog entries go in the YAML at `Commands:Path`; the workflow names them. Full catalog: `samples/commands.yaml`. All together: `samples/kanban.commands.workflow.yaml`. Syntax and safety rules: `docs/user-guide.md` ("Run a command on a transition").

Common: a failed command rejects the transition and writes nothing; `records` adds an activity on success; `env` lists the only variables the child sees.

## Lint gate

Submit is rejected until formatting is clean. No `records`: nothing to remember on success.

```yaml
lint:
  executable: {name: dotnet, args: [format, --verify-no-changes]}
  working-directory: "{worktree}"
  timeout: 5m
```

```yaml
- {from: backlog, to: in-review, trigger: submitted, roles: dev, run: [{command: lint}]}
```

## Test run with a record, optional filter

Server runs the suite instead of trusting the agent's claim. `records: test-run` writes a `clean` test-run activity. `filter` is optional: `--filter` is only passed when the workflow supplies it.

```yaml
run-tests:
  executable:
    name: dotnet
    args: [test, --nologo, {if: filter, args: [--filter, "{filter}"]}]
  working-directory: "{worktree}"
  inputs:
    filter: {pattern: "[A-Za-z0-9_.=&|!~()]{1,200}", required: false}
  timeout: 15m
  records: test-run
```

```yaml
- {from: backlog, to: in-review, trigger: submitted, roles: dev, run: [{command: run-tests}]}
```

Pair with a derived rule on `{activity: test-run, outcome: clean}` to label items as tested.

## Merge on approval

Merges the task branch when the reviewer approves. Conflict = non-zero exit = approval rejected with git's output. Retrying after a resolved conflict is safe; an already-merged branch is a no-op. Optional `message` switches `--no-edit` for `-m`.

```yaml
merge-branch:
  executable:
    name: git
    args:
      - -C
      - "{repo}"
      - merge
      - --no-ff
      - {if: message, args: [-m, "{message}"]}
      - {unless: message, args: [--no-edit]}
      - "{ref}"
  inputs:
    ref: "(?!-)[A-Za-z0-9][A-Za-z0-9/_.-]*"
    message: {pattern: "(?!-)[A-Za-z0-9 ._:,()/-]{1,120}", required: false}
  records: merge
```

```yaml
- {from: in-review, to: done, trigger: approved, roles: code-reviewer, when: {outcome: clean},
   run: [{command: merge-branch, with: {ref: "{branch}"}}]}
```

## Pull request

Open a PR instead of merging. `{output.<key>}` takes agent-supplied text, so its regex is the only barrier: keep it tight. `GH_TOKEN` is remapped from a server variable holding a narrowly scoped token; the child never sees the server's own `GH_TOKEN`.

```yaml
open-pr:
  executable:
    name: gh
    args:
      - pr
      - create
      - --head
      - "{head}"
      - --title
      - "{title}"
      - --body
      - "{item.id}"
      - {if: {input: draft, equals: "yes"}, args: [--draft]}
  working-directory: "{repo}"
  inputs:
    head: "(?!-)[A-Za-z0-9][A-Za-z0-9/_.-]*"
    title: "(?!-)[A-Za-z0-9 ._:,()/-]{1,120}"
    draft: {pattern: "yes|no", default: "no"}
  env: [PATH, HOME, GH_TOKEN: {from: AW_GH_TOKEN}]
```

```yaml
- {from: in-progress, to: in-review, trigger: submitted, roles: dev,
   run: [{command: open-pr, with: {head: "{branch}", title: "{output.title}"}}]}
```

The PR command fails if a PR already exists, so a retry after a later failure needs a guard command or a different step order.

## Publish

Push after the final step; the record is what gates `done`. `remote` has a default, so `with` may omit it.

```yaml
push:
  executable: {name: git, args: [-C, "{repo}", push, "{remote}", HEAD]}
  inputs:
    remote: {pattern: "(?!-)[A-Za-z0-9][A-Za-z0-9_.-]*", default: origin}
  records: merge
```

```yaml
- {from: merging, to: done, trigger: landed, roles: dev, run: [{command: push}]}
```

## Composite

`samples/kanban.commands.workflow.yaml`:

| Transition | Runs | Effect |
|---|---|---|
| task `submitted` | `lint`, `run-tests` | Rejected until format and tests pass; `test-run` recorded |
| task `approved` (code-reviewer) | `merge-branch` | Task branch merged; `merge` recorded |
| story `landed` (dev) | `push` | Pushed; `merge` recorded, so the story is `landed` and reaches `done` |

Order inside `run` matters: later commands don't run after a failure.

## Other ideas

- Build gate: `dotnet build -warnaserror`, `records: build`.
- Security scan: any CLI that exits non-zero on findings, as a gate on a review transition.
- Tag a release on `done`: `git tag {item.id}`.
- Notify: `curl` with a fixed URL and no inputs (never put a secret in `args`; pass it via `env`).
