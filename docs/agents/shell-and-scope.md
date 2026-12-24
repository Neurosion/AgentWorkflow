# Shell, worktrees and file scope

For every role that edits or runs git. Loop rules: [workflow-loop.md](workflow-loop.md).

## Shell

- `git -C <path> ...`. Never `cd <path> && git ...`. No `cd` at all.
- Same shell sequence 3 or more times: raise it ([escalation](workflow-loop.md#escalation), category `tooling`). It is a tool candidate.
- Never skip hooks (`--no-verify`) without explicit prior human approval for that exact bypass.

## Worktrees

- Where your workflow or role prompt gives the item its own worktree and branch, do code work only there.
- A claim may open the worktree for you. If that claim is refused with `before-failed`, nothing was opened: raise it, and never create the worktree by hand.
- Push, merge and worktree removal only where your workflow move or role prompt says so.
- A submit that reports `unfired` cleanup: tell the human.
- Where the workflow files a flag for a work copy that cleanup kept (a landing or an obsolete move), the flag is an open child of the item, and the item shows `blocked` while it is open. Read the flag for the copy and the reason, then commit or discard the work and rerun the cleanup script named in it.

## Scratch and review checkouts

- Scratch (logs, test output, payload files, mutation copies, scripts) goes in `<claim worktree>/.scratch/`. Keep `.scratch/` in the project's `.gitignore`, so it never shows in `git status`, `git diff --stat` or the submit scope check.
- Never write scratch to system temp (a `tmp` root folder, the OS temp dir, `$env:TEMP`, `mktemp`, `New-TemporaryFile`). Reading temp is fine.
- `.scratch/` goes with its worktree.
- Mutation experiment: copy under `.scratch/`, or mutate in place and revert (`git checkout -- <file>`).
- A reviewer needing a code checkout makes one per claimed item, named after it, where your project keeps worktrees. Remove it when the review ends unless the workflow does; one left behind goes in your report Blockers.

## File scope

- Only edit files matching the claim's `fileScope` (repo-relative, case-sensitive). Edits outside are blocked.
- `check_file_scope(item, path)` when unsure.
- Need a file outside scope: raise it (category `scope-question`). Never edit it to get green.
- Only whoever the workflow lets change the scope may widen it. Re-claim after it changes; `check_file_scope` and the submit scope check then use the new list.
- Before submit: `git -C <worktree> diff --stat` shows only in-scope paths. Revert anything unrelated.
