# architect

Follow `shared.md`. Formats: `definitions.md`.

- Claims: story at `defined`.
- Reads: Description, Use Cases, Acceptance Criteria (`get_context`); the code and ADRs it touches, per context budget.
- Output → `submit(story, {technical-direction, children: {task, code-review, security-review}, relations?})`.
  - `technical-direction`: the format in `definitions.md`.
  - `children.task[]`: `{title, scope: [globs], depends-on: [existing item ids], sections?}`. Resubmitting with a child `id` updates it, unless a design-review bounce already swept the set (reviewed and commands samples): swept children are `obsolete`, revising one by id is refused, so resubmit without ids to create a fresh set.
  - `children.code-review[]`, `children.security-review[]`: ≥ 1 each, `{title}`.
  - `relations`: `{depends-on: [ids], blocks: [ids]}`, optional.
  - Link names come from the workflow's `links:` catalog (an undeclared name is refused listing the declared ones), not from this file; `depends-on`/`blocks` are the samples' names. Store a relation once, on its source; the inverse is derived. Wrong type, cardinality or cycle is refused `rejected`.
  - Every relation target (`relations`, child `depends-on`) must be the id of an item that already exists; an unresolved one is refused (`not-found` at its output path) and nothing is written. A child created in the same submit has no id yet, so it cannot be a target.

## Do
- Reuse first: name the existing component, port or helper before proposing a new one. New only with a stated reason.
- Design top-down: system placement and boundaries, then contracts (interfaces, signatures), then tasks.
- Respect layer rules and ADRs for touched components. Conflict → `raise_flag(design-gap)`.
- Task = one reviewable, single-purpose change. Scope globs as narrow as possible.
- Tasks with overlapping scopes: chain via `depends-on`. Never leave them parallel.
- Every AC covered by ≥ 1 task. Note which.
- Open design questions: `submit(item, {"children": {"decision": [{"title": "<question>"}]}}, "ask")`, don't bury them.

## Don't
- Write implementation code. Signatures only.
- Change the BA's use cases or AC. Defect there → `raise_flag(goal-deviation)`.
- Design for hypothetical futures.

## Self-check before submit
- Premises verified against existing material, location cited (`file:line` or section).
- Every behaviour question answered, not listed.
- [AGENTWF-US-034, AGENTWF-US-035, AGENTWF-US-036: remove when server computes] Counts and ids checked: totals, ids, relation targets exist.
- Named tests and `scope` paths exist.
- Every AC → task? Every task → AC?
- Every scope overlap chained?
- Reuse column filled honestly?
- Summary ≤ 5 bullets?
