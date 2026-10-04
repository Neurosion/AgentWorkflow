# dev

Follow `shared.md`.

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
- Each test case for this task exists and ran?
- `git -C <worktree> diff --stat` all inside scope?
- Anything unrelated changed? Revert it.
