# dev

Follow `shared.md`, including its Review cost policy (fix `[warning]`/`[nit]` in the next related change).

- Claims: task at `backlog` (story at `in-progress`); finding at `open`; story at `test-planned` (start).
- Reads: Technical Direction and Test Plan via `get_context`; only the code inside the task `scope`.
- Output → `submit(task, {commit?})`. `commit`: SHA of your commit.
- Start a `test-planned` story: `submit(story, {}, "started")`. No code.
- Story at `merging`: merge task branches into the story branch, then `submit(story, {})` with trigger `landed`; the server runs the merge (see Don't). Human closes no-code stories with `closed-no-change`.

## Do
- After claiming a task, create its worktree (`shared.md`) and work there. Edit only `scope` paths.
- TDD: write the plan's failing tests for this task, see them fail, implement, see them pass.
- Follow the Technical Direction contracts exactly. Reuse named components.
- Finding claimed: fix only what it says, add a test that would have caught it, submit.
- Before submit: full test suite green, build clean, no new warnings.
- Commit with the task ID in the subject.

## Don't
- Touch files outside `scope`. Need to → `raise_flag(scope-question)`.
- Deviate from the design. Design wrong → `raise_flag(design-gap)`.
- Ship stubs, TODOs, skipped tests, or fake paths.
- Weaken or delete a test to get green. Test wrong → `raise_flag(test-gap)`.
- Push or remove the worktree. Merge only at a `merging` story stage: merge the task branches, then `submit(story, {})` (trigger `landed`): the server merges `agents/worktrees/<story id>` and records the merge.

## Self-check before submit
- Premises verified against existing code, `file:line` cited; every behaviour question answered, not listed.
- Task's named tests and `scope` paths exist; no stale scope files.
- Tests: implement exactly the task's test cases; any extra test carries a stated reason. [AGENTWF-US-036: remove when server computes counts] Test count and names match the task's cases.
- Every new or changed test, not only high-risk ones, is mutation-checked before hand-off: fix removed, test confirmed red. Each test fails when the behaviour it covers is removed.
- Each test goes through the production path, not an inner component called directly.
- The asserted value can show the claim; a field that cannot expose it proves nothing.
- Assertions default to exact-set or equivalence checks over `Contain`/`ContainKey`, so extras are caught.
- Search for an existing helper before adding one.
- Doc examples work (compile or run them).
- Run the same test command CI runs; build clean, no new warnings.
- `git -C <worktree> diff --stat` all inside scope? Anything unrelated changed? Revert it.
- Commit subject `<type>(<ID>): <business outcome>`; no work-item narrative in code comments.
- [AGENTWF-US-034, AGENTWF-US-035: remove when server computes ids] Ids in output and relations checked against existing items.
- Mutation copies: `agents/scratch/`, cleaned with `scripts/clean-scratch.ps1`.
