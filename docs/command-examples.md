# Command examples

Catalog commands that run around an action: lint, tests, merge, pull request, scope check, push, worktrees. Each example is one concern.

- Catalog entries go in the YAML at `Commands:Path`. The workflow names them in an action's `before` or `after`.
- Full catalog: `samples/commands.yaml`. All together: `samples/features/18-commands.workflow.yaml`.
- Syntax and safety rules: [workflow reference](workflow-reference.md#commands).

How steps behave:

| Step | Runs | On failure |
|---|---|---|
| `before` | Ahead of the commit | The submit is rejected and nothing is written |
| `after` | Once the item is committed | Only listed in `unfired` |

- `env` lists the only variables the child process sees. The examples leave it out unless it matters; the sample catalog sets it on every command.
- The examples show only the action. A real action also needs `uses: leave` (or its own lease handling), as in the samples.
- Steps in `before` run in order; after a failure the later ones do not run.
- `fire: <trigger>` on an `after` step submits the command's JSON stdout as that trigger on the same item (role `system`) once the item is committed. Example: `{command: clean-task-worktrees, fire: cleanup-skipped}` files one flag per work copy the cleanup kept. Blank stdout files nothing; a failure goes to `unfired`. See [workflow reference](workflow-reference.md#commands).
- Without `--commands`, `validate-workflow` fails a workflow that names a command.

## Lint gate

Submit is rejected until formatting is clean.

```yaml
lint:
  executable:
    name: dotnet
    args:
      - format
      - --verify-no-changes
  working-directory: "{worktree}"
  timeout: 5m
```

```yaml
# task `backlog`.actions
submitted:
  uses: leave
  roles: dev
  to: in-review
  before: [lint]
```

## Test run with an optional filter

The server runs the suite instead of trusting the agent's claim. `filter` is optional; `--filter` is passed only when the workflow supplies it.

```yaml
run-tests:
  executable:
    name: dotnet
    args:
      - test
      - if: filter
        args:
          - --filter
          - "{filter}"
          - "-p:VSTestCLIRunSettings=xUnit.DiagnosticMessages=true"
          - "-p:VSTestLogger=console%3Bverbosity=normal"
      - unless: filter
        args:
          - "-p:VSTestCLIRunSettings=RunConfiguration.TreatNoTestsAsError=true"
  working-directory: "{worktree}"
  inputs:
    filter:
      pattern: "[A-Za-z0-9_.=&|!~()]{1,200}"
      required: false
  timeout: 15m
  max-output: 8388608
  expect-output: '(?i)\btotal(?: tests)?:\s*[1-9]'
  reject-output:
    pattern: '(?m)Discovered:\s+\S+ \(0 test cases[^\r\n]*|\S+\.dll \([^)]*\) Zero tests ran'
    message: 'tests were not found: a test project lost test discovery.'
  env:
    - PATH
    - HOME
    - DOTNET_ROOT
    - TESTINGPLATFORM_EXITCODE_IGNORE: "8"
    - DOTNET_CLI_UI_LANGUAGE: "en"
```

```yaml
# task `backlog`.actions
submitted:
  uses: leave
  roles: dev
  to: in-review
  before: [run-tests]
```

- On Windows a `dotnet` command also needs `USERPROFILE`, `APPDATA`, `LOCALAPPDATA`, `TEMP`, `TMP`, `SystemRoot`, `ProgramFiles`, `ProgramFiles(x86)` and `ProgramData` in `env`. Without them NuGet restore fails with `Value cannot be null (Parameter 'path1')`. The full list is in `samples/commands.yaml`.
- `expect-output` fails a run that ran no test (VSTest reports exit code 0). `max-output` lifts the 64 KiB default. `TESTINGPLATFORM_EXITCODE_IGNORE` lets a project with no selected test pass. No `--nologo`: Microsoft.Testing.Platform hands it to each test app.
- Unfiltered, `TreatNoTestsAsError` fails a VSTest project that ran no test. Filtered, `reject-output` fails a run whose xunit `Discovered:` line shows 0 test cases, or whose test app prints `Zero tests ran`, with `command-failed` before the exit code is read.
- Limits: only the xunit VSTest adapter prints `Discovered:`, and a legitimately empty xunit project fails a filtered run. Leave it out of the solution run.

## Merge on approval

Merges the task branch when the reviewer approves.

- A conflict gives a non-zero exit, and the approval is rejected with git's output.
- Retrying after a resolved conflict is safe. An already-merged branch is a no-op.
- Optional `message` switches `--no-edit` for `-m`.
- This example does not test the merged result. The sample workflow instead moves an approved task to `merging` and runs `merge-task` from `after`, which tests the merge in a throwaway worktree before moving the story branch ([user guide](user-guide.md#task-branches-and-the-story-branch)).

```yaml
merge-branch:
  executable:
    name: git
    args:
      - -C
      - "{repo}"
      - merge
      - --no-ff
      - if: message
        args:
          - -m
          - "{message}"
      - unless: message
        args:
          - --no-edit
      - "{ref}"
  inputs:
    ref: "(?!-)[A-Za-z0-9][A-Za-z0-9/_.-]*"
    message:
      pattern: "(?!-)[A-Za-z0-9._:,()/-]{1,120}"
      required: false
```

```yaml
# task `in-review`.actions
approved:
  uses: leave
  roles: code-reviewer
  to: done
  when:
    outcome: clean
  before:
    - command: merge-branch
      with:
        ref: "{branch}"
```

## Pull request

Opens a PR instead of merging.

- `{output.<key>}` takes agent-supplied text, so its regex is the only barrier. Keep it tight.
- `GH_TOKEN` is remapped from a server variable holding a narrowly scoped token. The child never sees the server's own `GH_TOKEN`.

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
      - if:
          input: draft
          equals: "yes"
        args:
          - --draft
  working-directory: "{repo}"
  inputs:
    head: "(?!-)[A-Za-z0-9][A-Za-z0-9/_.-]*"
    title: "(?!-)[A-Za-z0-9._:,()/-]{1,120}"
    draft:
      pattern: "yes|no"
      default: "no"
  env:
    - PATH
    - HOME
    - GH_TOKEN:
        from: AW_GH_TOKEN
```

```yaml
submitted:
  uses: leave
  roles: dev
  to: in-review
  before:
    - command: open-pr
      with:
        head: "{branch}"
        title: "{output.title}"
```

- Full flow: `samples/features/20-pull-request.workflow.yaml`. The claim opens a worktree. Submit runs lint and tests, runs `push-branch` (in `samples/commands.yaml`) and opens the PR, all before the commit. Approval removes the worktree.
- An output schema checks the PR title before it reaches `gh`.
- The PR command fails if a PR already exists. A retry after a later failure needs a guard command or a different step order.

## Scope check on submit

Holds a client without an edit hook to the item's file scope.

- `changed-files` prints the files the task branch changed against `base`, one per line. It lists committed changes from the merge-base diff, so later commits on `base` are not counted.
- `as: changed` keeps that output. The built-in `scope-offenders` refuses the submit and names every out-of-scope file at once.
- `base` has no default. Name the branch the task branch was cut from.

```yaml
changed-files:
  executable:
    name: git
    args:
      - -C
      - "{worktree}"
      - -c
      - core.quotepath=off
      - diff
      - --name-only
      - --no-renames
      - "refs/heads/{base}...HEAD"
      - --
  inputs:
    base: "(?!-)[A-Za-z0-9][A-Za-z0-9/_.-]*"
```

```yaml
# task `backlog`.actions; the task type has `file-scope: scope`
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

- Uncommitted edits are not seen. `--no-renames` lists both paths of a move; `refs/heads/{base}` stops a tag named like the base from emptying the diff.
- Tasks sharing a story worktree use `{item.parent.worktree}` in place of `{worktree}`. Earlier tasks not yet on `main` show in the diff, so give each task its own branch or a scope that covers them.
- Full flow: `samples/features/19-path-sets.workflow.yaml`.

## Publish

Pushes as the last step before `done`. `remote` has a default, so `with` may omit it.

```yaml
push:
  executable:
    name: git
    args:
      - -C
      - "{repo}"
      - push
      - "{remote}"
      - HEAD
  inputs:
    remote:
      pattern: "(?!-)[A-Za-z0-9][A-Za-z0-9_.-]*"
      default: origin
```

```yaml
# story `merging`.actions
landed:
  uses: leave
  roles: dev
  to: done
  before: [push]
```

## Worktree per task

The server has no `open_worktree` tool. Commands do it, in this order:

| Step | Does | Skips itself when |
|---|---|---|
| `open-worktree` | Cuts a new `{branch}` from `refs/heads/<base>` | The branch exists, loose or packed (`unless: {succeeds: branch-exists}`) |
| `prune-worktrees` | Runs `git worktree prune`: drops the registration of a worktree directory deleted by hand, which git otherwise refuses to attach again | Never skips |
| `attach-worktree` | Checks an existing branch out | `{worktree}/.git` exists |

- The sample workflow's task claim runs `prepare-task-worktree` instead, which cuts the worktree from the story branch and merges finished dependencies first. Its finding claim uses the three steps above.
- `base` is a required input of `open-worktree`; without it the claim fails with `invalid-input`. Re-claiming changes nothing. Needs `Worktree:RepoRoot`.

```yaml
# task states
backlog:
  actions:
    claim:
      roles: dev
      before:
        - command: open-worktree
          with:
            base: main
        - prune-worktrees
        - attach-worktree
      if:
        parent-in: in-progress
    submitted:
      uses: leave
      roles: dev
      to: in-review
      before: [lint, run-tests]
      after: [remove-worktree]
```

- A failing `before` on a claim fails the claim, and the item stays unclaimed. `remove-worktree` in `after` runs once the submit is committed; a bounce to `backlog` reopens it on the next claim.
- `{branch}` comes from `Worktree:BranchPattern` (default `task/{id}`), `{worktree}` from `Worktree:PathPattern` (default `agents/worktrees/{id}`, under `Worktree:RepoRoot`).
- Cleanup: `remove-worktree` has no `--force`, and `delete-branch` uses `git branch -d`, so uncommitted or unmerged work is kept. A refusal is reported as `unfired`. Example: `samples/agentworkflow.workflow.yaml`, `landed`.
