# Command examples

Action `before`/`after` steps, one concern each. Catalog entries go in the YAML at `Commands:Path`; the workflow names them. Full catalog: `samples/commands.yaml`. All together: `samples/kanban.commands.workflow.yaml`. Syntax and safety rules: `docs/user-guide.md` ("Run a command around an action").

Common: `before` runs ahead of the commit, so a failed command rejects the submit and writes nothing; `after` runs once the item is committed and a failure only lands in `unfired`; `records` adds an activity on success; `env` lists the only variables the child sees.

## Lint gate

Submit is rejected until formatting is clean. No `records`: nothing to remember on success.

```yaml
lint:
  executable: {name: dotnet, args: [format, --verify-no-changes]}
  working-directory: "{worktree}"
  timeout: 5m
```

```yaml
submitted: {roles: dev, to: in-review, before: [lint]}      # in task `backlog`.actions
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
submitted: {roles: dev, to: in-review, before: [run-tests]}  # in task `backlog`.actions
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
approved:                                                    # in task `in-review`.actions
  roles: code-reviewer
  to: done
  when: {outcome: clean}
  before: [{command: merge-branch, with: {ref: "{branch}"}}]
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
submitted:
  roles: dev
  to: in-review
  before: [{command: open-pr, with: {head: "{branch}", title: "{output.title}"}}]
```

A complete flow (claim opens a worktree; submit runs lint and tests, runs `push-branch`, opens the PR, all before the commit; approval removes the worktree) is `samples/features/11-pull-request.workflow.yaml`; `push-branch` is in `samples/commands.yaml`. The PR title is checked by an output schema before it reaches `gh`.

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
landed: {roles: dev, to: done, before: [push]}               # in story `merging`.actions
```

## Composite

`samples/kanban.commands.workflow.yaml`:

| Action | Runs (`before`) | Effect |
|---|---|---|
| task `submitted` | `lint`, `run-tests` | Rejected until format and tests pass; `test-run` recorded |
| task `approved` (code-reviewer) | `merge-branch` | Task branch merged; `merge` recorded |
| story `landed` (dev, from `merging`) | `push` | Pushed; `merge` recorded, which the story's done gate needs |

Order inside `before` matters: later commands don't run after a failure.

## Worktree per task

The server has no `open_worktree` tool; a command does it. `open-worktree` is idempotent (`unless: {exists: "{worktree}/.git"}` skips it when the worktree is there) and needs `Worktree:RepoRoot`. Open it on the claim so the lease holder has a checkout, remove it when the work is done. `kanban.commands.workflow.yaml` opens it on the dev's task claim (`before: [open-worktree]`) and runs lint/tests/merge in it and removes it after the review approves (`after: [remove-worktree]`).

```yaml
backlog:                                       # task states
  actions:
    claim: {roles: dev, before: [open-worktree], guards: {parent-in: in-progress}}
    submitted: {roles: dev, to: in-review, before: [lint, run-tests], after: [remove-worktree]}
```

A `before` on a claim that fails makes the claim fail (the item stays unclaimed). `remove-worktree` in `after` removes it only once the submit is committed; if the review bounces the task back to `backlog` the next claim reopens it. Variables: `{branch}` from `Worktree:BranchPattern` (default `task/{id}`), `{worktree}` from `Worktree:PathPattern` (default `agents/worktrees/{id}`, under `Worktree:RepoRoot`).

## Other ideas

- Build gate: `dotnet build -warnaserror`, `records: build`.
- Security scan: any CLI that exits non-zero on findings, as a gate on a review transition.
- Tag a release on `done`: `git tag {item.id}`.
- Notify: `curl` with a fixed URL and no inputs (never put a secret in `args`; pass it via `env`).
