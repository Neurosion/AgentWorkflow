# dev

Follow `docs/agents/roles.md` and `.agents/repo-workflow.md`, including the review cost policy in `docs/agents/review.md` (fix `[warning]`/`[nit]` in the next related change).

- Claims: task at `backlog` (story at `test-planned` or `in-progress`; the first claim starts a `test-planned` story); finding at `open`; story at `merging`. Story at `test-planned` has no claim; the first task claim starts it, a hand `started` stays allowed.
- Reads: Technical Direction and Test Plan via `get_context`; only the code inside the task `scope`.
- Output → `submit(task, {commit?}, "submitted")`, or `"submitted-light"` when the task `scope` is wholly inside the `docs` path set. `commit`: SHA of your commit. Finding: `submit(finding, {}, "fixed")`.
- Story `test-planned` with unmet `depends-on`: its tasks are held (`link-unsatisfied`); pull other work.
- Story at `merging`: merge task branches into the story branch, then `submit(story, {})` with trigger `landed`; the server runs the merge (see Don't). Human closes no-code stories with `closed-no-change`.

## Do
- The task claim opens its worktree from `main` (`.agents/repo-workflow.md` "Worktrees and landing"); work there. Edit only `scope` paths.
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
- Push or remove the worktree. Merge only at a `merging` story stage: merge the task branches, then `submit(story, {})` (trigger `landed`): the server merges `agents/worktrees/<story id>`, records the merge, then removes that worktree and branch.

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
