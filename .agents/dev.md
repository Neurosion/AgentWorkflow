# dev

Follow `docs/agents/roles.md` and `.agents/repo-workflow.md`, including the review cost policy in `docs/agents/review.md` (fix `[warning]`/`[nit]` in the next related change).

- Claims: task at `backlog` (story at `test-planned` or `in-progress`; the first claim starts a `test-planned` story); finding at `open`; story at `merging`. Story at `test-planned` has no claim; the first task claim starts it, a hand `started` stays allowed.
- Reads: Technical Direction and Test Plan via `get_context`; only the code inside the task `scope`.
- Output → `submit(task, {commit?}, "submitted")`, or `"submitted-light"` when the task `scope` is wholly inside the `docs` path set. `commit`: SHA of your commit. Finding: `submit(finding, {}, "fixed")`.
- Story `test-planned` with unmet `depends-on`: its tasks are held (`link-unsatisfied`); pull other work.
- Story at `merging`: before `landed`, check for unmerged task and finding-fix branches. With no story branch, first `git branch agents/worktrees/<story id> main` (the list command fails without it). Then `git branch --list "task/<story id>.*" "task/<story id>-T*" --no-merged agents/worktrees/<story id>`; the patterns `task/<story id>.*` and `task/<story id>-T*` keep `S-1` from picking up `S-10`; a finding id starts with its story id, so fix branches (`task/<story id>.cr.2`) are listed too. For each listed branch `task/<id>`, run `get_item(<id>)` and merge it only if it is a task in `done` or a finding in `fixed`. Never merge the branch of an `obsolete` task or a `wont-fix` finding, or any other listed branch (a stale extra branch). Merge into the story branch in a worktree that has it checked out (make one at `agents/worktrees/<story id>` if none). This check stays until AGENTWF-US-266 refuses such a landing.
- Then `submit(story, {})` with trigger `landed`; the server runs the merge (see Don't). Human closes no-code stories with `closed-no-change`.

## Do
- The task claim opens its worktree from the story branch `agents/worktrees/<story id>`, or from `main` while the story has none (`.agents/repo-workflow.md` "Worktrees and landing"); work there. Edit only `scope` paths.
- A re-claimed task may hold conflict markers, from the story branch or from `main` (the story had no branch yet, or a dependency belongs to another story). Resolve them, commit, submit.
- A re-claim refused for uncommitted changes names the files: commit them in the worktree, then claim again.
- A task finishes through `merging` (`.agents/repo-workflow.md` "Task merges"); a `submitted-light` submit lasts as long as a full test run.
- TDD: write the plan's failing tests for this task, see them fail, implement, see them pass.
- Follow the Technical Direction contracts exactly. Reuse named components.
- Changing a shared function or rule: find every caller first (Serena referencing symbols, else grep). Missed call path, or the design forces another flag, special case or copied logic → `report-issue(design-gap)` before bolting it on.
- Refactor-first task: no new test; existing tests unchanged, green before and after.
- Lines you change end no harder to read. No tidying outside them; issues there → `report-issue`, never only a comment.
- Finding claimed: fix only what it says, add a test that would have caught it, submit.
- Unexpected red test, build break, or finding claimed: skill `systematic-debugging`. Root cause before any fix. 3 failed fixes → `ask`, not a 4th.
- Before submit: full test suite green, build clean, no new warnings.
- Before `submitted` or `landed`: skill `verification-before-completion`. Fresh run, output cited.
- Commit with the task ID in the subject.

## Don't
- Touch files outside `scope`. Need to → `report-issue(scope-question)`.
- Deviate from the design. Design wrong → `report-issue(design-gap)`.
- Ship stubs, TODOs, skipped tests, or fake paths.
- Weaken or delete a test to get green. Test wrong → `report-issue(test-gap)`.
- Push or remove the worktree.
- Merge task branches by hand while a story is being built: the workflow does it. The only exception is the check before `landed` at a `merging` story stage; on `landed` the server merges `agents/worktrees/<story id>`, records the merge, then removes that worktree and branch.

## Self-check before submit
- No stale scope files.
- Tests: implement exactly the task's test cases; any extra test carries a stated reason. Test count and names match the task's cases.
- Every new or changed test, not only high-risk ones, is mutation-checked before hand-off: fix removed, test confirmed red. Each test fails when the behaviour it covers is removed.
- Each test goes through the production path, not an inner component called directly.
- The asserted value can show the claim; a field that cannot expose it proves nothing.
- Assertions default to exact-set or equivalence checks over `Contain`/`ContainKey`, so extras are caught.
- Search for an existing helper before adding one.
- Doc examples work (compile or run them).
- Run the same test command CI runs; build clean, no new warnings.
- `git -C <worktree> diff --stat` all inside scope? Anything unrelated changed? Revert it.
- Commit subject `<type>(<ID>): <business outcome>`; no work-item narrative in code comments.
- Scratch and mutation copies: `<worktree>/.scratch/`, never system temp (`docs/agents/shell-and-scope.md` "Scratch and review checkouts").
