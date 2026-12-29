# Repo workflow

This repository only. Not installed into other projects; it adds this repo's workflow to the shipped guides in `docs/agents/`.

## Per role (`samples/agentworkflow.workflow.yaml`)

Triggers are the action names; pass them as `trigger` where not inferred. This table is the claim ownership: each claimable state is claimed by one role. `samples/default.workflow.yaml` has other roles, states and triggers; `get_item(item)` lists the moves of whichever workflow is loaded.

| Role | Claims | Submit output |
|---|---|---|
| `business-analyst` | story `backlog` | `drafted`: `{description, use-cases, criteria}` → `definition-review` |
| `architect` | story `defined`; spike `backlog` | Story `drafted` → `design-review`: `{technical-direction, relations?: {depends-on}, items: [{key?, type: task, title, scope?, depends-on?, sections?}, {type: code-review, title}, {type: security-review, title}]}` (new entries only; an `id` is refused; a filed child is revised or retired by its own move, below; at least one open task, code-review and security-review must remain); needs a `Description` section. Spike `drafted` → `in-review`: `{answer}` |
| `architect` (side action) | none: story `in-progress`, no lease | `submit(story, {items: [{key?, type: task, title, scope?, depends-on?, sections?}]}, "scope-changed")` → `{created: [ids]}`. Adds tasks to a running story. `items` needs at least one entry, all `task`. Each `depends-on` is an existing task of this story that can still be done, or `<story id>.<key>` of an entry in the same submit; another story's task, a missing id, an `obsolete` task or a cycle is refused and nothing is written. Any other story state refuses the move, naming the state. The story, its lease and tasks in flight are untouched; the story does not advance to `in-review` while a new task is open. |
| `business-analyst`, `architect`, `human` (edit in place) | none: story `backlog`; no live lease held by anyone else | `definition-revised` `{title?, brief?, description?, "use-cases"?, criteria?: [{id, text}]}` rewords definition text (`criteria` entries reword existing `AC<n>`, unknown id refused). `criteria-added` `{criteria: [text...]}` appends criteria. State and lease stay. |
| `architect`, `human` (edit in place) | none: story `defined`; no foreign live lease | `definition-revised`, `criteria-added` as above (design found a gap), and `direction-revised` `{technical-direction}`. |
| `architect`, `human` (reopen) | none: story `architected` or `test-planned`; no foreign live lease | `definition-reopened` (same output as `definition-revised`), `criteria-reopened` (as `criteria-added`), `direction-reopened` `{technical-direction}`. Writes the text and returns the story to `defined`, so design review and the test plan run again. |
| `architect`, `human` (amend) | none: story `architected` or `test-planned`; no foreign live lease | `direction-amended` `{technical-direction}` replaces the direction and lands in `architected` (from `test-planned` it returns there; from `architected` the state stays). It skips design review: small targeted edits only. Changed design decisions, components or criteria still need `direction-reopened`. QA holding the story lease in `architected` refuses it `lease-held`; ask QA to `release` (or a human releases), then amend. Other roles get `role-denied`; other states have no such move (`no-action`). Children and the `test-plan` are untouched. |
| `qa` (kept plan) | story `architected` with a non-blank `test-plan` | `plan-resubmitted` `{}` → `plan-review` without resending the plan. After an amend, patch the plan with `test-plan-revised`, then `plan-resubmitted`; `drafted` with the full plan still works. |
| `architect`, `human` (filed child) | none: a task in `backlog`, a code-review or security-review in `pending`; no live lease held by anyone else | `task-revised` (task) and `review-revised` (reviews) `{title?, description?, depends-on?}` replace the named parts whole (a list too; `[]` clears; every id in `depends-on` must exist, a cycle is refused). State and lease stay. `retired` `{}` ends a task as `obsolete`. On a review it needs `{reason}` and ends the review as `retired`: not done, will not be done, never counted as passed. The story's review gate passes only when every review is passed or retired and at least one code review and one security review passed. A task's scope has its own move, `scope-revised`. A design submit never names a filed child: leave it out to keep it. |
| `architect`, `human` (scope) | none: task in a non-final state (not `done` or `obsolete`); a live lease of any actor does not refuse it | `scope-revised` `{scope: [globs]}` replaces the task's `scope` with the list (at least one entry, no duplicates, same path pattern as the part). State and lease stay: a holder keeps lease and expiry and reads the new list without a re-claim. Other roles get `role-denied`; a final task has no such move. The old scope is not kept: the store log holds only an action entry with actor and time, so name the old paths in the flag answer or a note when they matter. |
| `architect`, `human` (rank) | none: story or spike in any non-terminal state; a foreign live lease is allowed | `priority-set` `{priority: integer >= 0 \| null}`: lower = claimed sooner, `null` clears. State and lease stay. Only story and spike are ranked; tasks, findings and other children take their top-level parent's priority in `claim_next` (their own field is ignored). Unset comes last, ties by age (created-at; an item without one sorts oldest), then id. Other roles get `role-denied`; terminal states and child types get `no-action`. |
| `qa`, `human` | none: story `architected`; no foreign live lease | `test-plan-revised` `{test-plan}` edits in place, state stays. |
| `qa`, `human` (reopen) | none: story `test-planned`; no foreign live lease | `test-plan-reopened` `{test-plan}`: writes it and returns the story to `architected` for plan review. |
| `architect` / `human` | none: story `in-review` | `changes-requested` → `defined`: review asked for changes the tasks cannot cover |
| `qa` | story `architected` | `drafted`: `{test-plan}` → `plan-review` |
| `spec-reviewer` | story `definition-review`, `design-review`, `plan-review`; spike `in-review` | `{outcome, findings: [{title, text}], met, unmet, unmet-reasons?, note?}`; triggers `approved` / `changes-requested` / `escalated`. `design-review` `changes-requested` may add `obsolete: [child ids]`. Plan-review `approved` needs at least one task and one of each review under the story. |
| `dev` | task `backlog` once story `test-planned` or `in-progress`; finding `open`; story `merging` | Task: `submitted` (scope not wholly inside the `docs` path set) → `in-review`; `submitted-light` (scope wholly inside it) → `merging`; both `{commit?}`, name the trigger. Finding: `fixed`, `{}`. Story `merging`: `landed`, `{}`. Story `test-planned` has no claim: the first task claim starts it (`in-progress`, actor = the claiming dev) unless its `depends-on` is unmet, which holds the tasks. A hand `submit(story, {}, "started")` stays allowed. |
| `code-reviewer` | task `in-review`; code-review `pending` once story `in-review` | Task: `{outcome, findings: [{title, text}], met, unmet, unmet-reasons?, note?}`. Code-review: `{outcome, findings: [{title, depends-on?}], met, unmet, unmet-reasons?, note?}` (each finding becomes a finding item). Triggers `approved` / `changes-requested` / `escalated`. `met`/`unmet`: see [review.md](../docs/agents/review.md). |
| `dev`, `code-reviewer`, `human` | none: task `merging` | `merge-retried` `{}`: runs the merge of a task left there again ("Task merges" below) |
| `security-reviewer` | security-review `pending` once story `in-review` | As code-review. |
| `human` | none | `assign`; `submit(decision, {"answer": "..."}, "answer")`; `submit(story, {}, "approved"\|"closed-no-change"\|"delivered"\|"cancelled")`; `submit(flag, {}, "resolved"\|"superseded")`; finding `wont-fix`; `submit(<item>, {}, "obsoleted")` (human-only; stage roles get `role-denied`). `cancelled` on a story ends every open descendant; `delivered` (any open state to done, for work landed outside the workflow) closes them the same way. Human moves need no lease. |

A relation kind the workflow's `links:` does not declare is refused: `relations` takes `depends-on` only here, `blocks` is refused.

Every claiming role may `ask` and `release`. Definition readers (orchestrator) have `get_workflow`.

## Skills (Claude Code only)

- A role prompt may name `systematic-debugging`, `verification-before-completion` or `test-driven-development`. Skills live in `.claude/skills/`.

## Worktrees and landing

- Code work only in the claim's worktree `agents/worktrees/<task-id>`, branch `task/<task-id>`.
- The task claim opens it (`before: [prune-worktrees, {command: prepare-task-worktree, ...}]` in `samples/agentworkflow.workflow.yaml`). A new branch is cut from the story branch `agents/worktrees/<story id>`, or from `main` while there is none. Done same-story dependencies the story branch lacks are merged into it first.
- A re-claim of a clean worktree takes in the story branch, and `main` when a dependency is of another story or a refused merge has no story branch to run against. A conflict leaves markers and the claim succeeds. A worktree with a merge in progress is left as it is. A dirty one is too, unless it lacks the code a refused merge ran against: then the claim is refused naming the files.
- The claim is also refused when a dependency is unfinished, a dependency of another story is not on `main`, older dependency code conflicts or fails the suite, or the worktree is not on its task branch. The refusal is `before-failed` and its reason says which. A lock not obtained (another merge is running): claim again later. For any other reason, `report-issue(tooling)`; never create the worktree by hand.
- A claim that merges older done tasks lasts as long as a full test run. If the call is lost, claim the same task again: it picks up the result, or repeats the merge if the run was stopped.
- Merge only at a `merging` stage (dev); landing submits `{}`, server runs the merge, then removes the story worktree and deletes its branch (`-d`, so unmerged work is kept). If landing reports `unfired` cleanup, tell the human.
- Story landing removes the story's task worktrees (`agents/worktrees/<story id>.*`) and their `.scratch/`. A copy holding only ignored `artifacts/`, `.agentworkflow/`, `bin/`, `obj/` or `.scratch/` counts as clean; a task branch whose commits are all on main (also by patch equivalence) is deleted.
- A copy cleanup keeps (unsaved changes, untracked or other ignored files, unmerged commits) becomes one open `flag` child of the item (`cleanup-skipped`, role `system`), also under an item already `done`; the item then shows `blocked`. Find them with `query_work_items {type: flag, status: open}`.
- Moving a story or task to `obsolete` (`obsoleted`, task `retired`) removes its clean copies; a branch with commits not on main is kept, with no flag. Another story's copies (`S-10` vs `S-1`) and `.claude/worktrees/` are never touched.
- A reviewer needing a code checkout makes one per item: `git -C <repo-root> worktree add --detach agents/worktrees/rv-<item-id> <ref>`; `<item-id>` is the item you claimed.
- Workflow `after` steps (`remove-review-checkouts`, see `samples/commands.yaml`) remove a clean `rv-<item-id>` when the review passes or is sent back, and at landing. At landing and obsolete moves a dirty one is kept and filed as a flag (above); at review transitions it is kept and named in the submit result's `unfired`: copy that line into your report Blockers.

## Task merges

- Task path: `approved` or `submitted-light` move the task to `merging`; the server then fires `merged` to `done` (the `merge-commit` part names the merge) or `merge-refused` to `backlog` with a review finding `Merge refused: <kind>`. Kinds: conflict, tests-failed, no-test-results, branch-unavailable.
- The merge runs the full suite in a throwaway worktree and moves the story branch only on a pass. `main` and the remote are not written. The call lasts as long as that run.
- A dependent task cannot be claimed while its dependency is in `in-review` or `merging`.
- A task left in `merging` (lock not obtained, git failure, command timeout, lost call, server stop): submit `merge-retried`.
- On `plan-pending`, the merge is still running (wait) or was interrupted (tell an operator). The operator runs `aw resolve-plan <plan id> adopt`, which can last as long as a full test run; then submit `merge-retried` again. Do not use `discard` while a merge may still be running.
- While a merge runs, every other move on the task is refused `plan-pending`, including `obsoleted` and a cancel of its story.

## Scope and filed children

- `scope-question`: the architect or a human fires `scope-revised` `{scope: [globs]}` on the task, then `resolved` on the flag. The task's scope is replaced, not merged. A live lease does not refuse the revise; the holder keeps the claim and reads the new list without a re-claim. The old scope is not kept: write it into the flag answer or a note when it matters.
- A child already filed changes through its own move on that child: `task-revised`, `review-revised` or `retired`, or `scope-revised` for a task's scope.

## Review

- Code-review and security-review judge the story's criteria (`review: {covers: criteria, of: parent}`); task and spec reviews judge the item's own.
- Findings: `{title, text}` on task and spec reviews; `{title, depends-on?}` on code-review and security-review (each becomes a finding item; `sections` is refused).
- Blocking also: a diff breaking the direction's structure fit (adds a special case it refactors away, skips the refactor task).
- Structure fit breach clears only when verdict and code agree: the dev conforms, or the architect amends (`scope-changed`, `task-revised`, answer on a `design-gap` flag). Reviewer keeps it blocking until then.
- Design review: a missing structure fit verdict, or `extends` the code contradicts, is a `[blocker]`.
- Open questions apply at `definition-review`, `design-review` and `plan-review`.
