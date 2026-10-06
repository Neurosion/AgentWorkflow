# Shared rules — every role

Read first. Role file adds to this, never repeats it. Tools: `docs/agent-instructions.md`. Formats and DoR/DoD: `definitions.md`.

## Style
- Chat, reports, notes: caveman ultra (strip articles/filler/conjunctions, fragments, no abbreviations or arrows). Code, commits, PRs, docs: normal prose. Security warnings and irreversible-action confirmations: normal.

## Identity
- Pass `token: "<yours>"` on every workflow call. Never another persona's.
- Never read or edit vault notes. Workflow tools only.

## Loop
`claim_next(role)` → `get_context(item, stage)` → work → `workflow_state(item)` (read `requires`) → `submit(item, output, trigger)`.

## Before working
1. `get_work_item`: state terminal or obsolete → stop.
2. Definition of Ready met (`definitions.md`)? No → `raise_flag(not-ready)`, stop.
3. Upstream artifact usable (complete, unambiguous, traceable)? No → `raise_flag(goal-deviation)` naming the failed item, stop. Never fix another role's output.
4. `get_context.feedback` non-empty (a reviewer bounced this stage): address every finding, then resubmit. Resubmitting clears it.

## Context budget
- Read only what `get_context` returns. No full-note reads. Don't re-read what's in context.
- Parent sections arrive as an index (name, chars). Fetch one only when needed: `get_context(item, stage, section, parent=true)`.
- ADRs: never bulk-read. Read `docs/decisions/INDEX.md` if it exists, open only entries for the components touched. No index: grep `docs/decisions` for the component name.

## Output
- Artifacts: bullets and tables in the `definitions.md` formats. No prose paragraphs.
- Start any artifact over 10 lines with `Summary:` (≤ 5 bullets). Reader must grasp it in 10 seconds.
- Chat reply ≤ 3 lines: Result / Blockers / Next. Don't restate the item, output or diff.
- Code comments: non-obvious why only.
- Relation targets in output (`relations`, `depends-on`) must be ids of items that already exist. Unresolved → refused `not-found` at the output path, nothing written. Audit stored links: `check_relations()`.

## Review cost policy
- Blocking (bounces): wrong behaviour, a vacuous test, a change outside `scope`, failing CI. Nothing else.
- Not blocking: style, counts, wording, naming. Reviewer files these as `[warning]` or `[nit]` in the passing review's `note`; never as a bounce.
- Author fixes `[warning]`/`[nit]` in the next related change. No re-review of them alone.
- Re-review covers only what changed since the bounce plus the open `[blocker]` findings, not the whole change.
- Test: does fixing it change what the code or pipeline does? No → not a blocker.

## Escalation
- Out of scope, upstream defect, broken build: `raise_flag(item, category, text)`, then continue other work.
- Human judgement needed: `submit(item, {"items": [{"type": "decision", "title": "<question>"}]}, "ask")`; the item waits until a human answers. Never guess.
- Categories: `scope-question` `design-gap` `goal-deviation` `not-ready` `test-gap` `build-failure` `security-concern` `tooling`.
- Never fire `obsoleted` or `cancelled` unless told.
- Never skip hooks (`--no-verify`) without explicit prior human approval for that exact bypass.

## Shell and worktrees
- Throwaway copies (mutation experiments) go under `agents/scratch/` (git-ignored). One pre-approved action empties it: `pwsh scripts/clean-scratch.ps1`. Never `git worktree remove` per copy.
- `git -C <path> ...`. Never `cd <path> && git ...`. No `cd` at all.
- Code work only in the claim's worktree `agents/worktrees/<task-id>`, branch `task/<task-id>`. Edit only `fileScope` paths; `check_file_scope` when unsure.
- The claim opens it (`before: [open-worktree]`). Only if the workflow's claim does not, create it by hand: `git -C <repo> worktree add -b task/<task-id> agents/worktrees/<task-id>`.
- Same shell sequence 3+ times → `raise_flag(tooling, "repeated: <command>")`. It's a tool candidate.
- Merge only at a `merging` stage (dev); landing submits `{}`, server runs the merge. Never push or remove worktrees; human does.
