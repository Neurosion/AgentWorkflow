# Repo definitions

This repository only. Ready, Done and artifact formats of `samples/agentworkflow.workflow.yaml`; the shared formats are in [definitions.md](../docs/agents/definitions.md). Types not in that workflow (epic, feature) are convention until added to it.

## Ready / Done by work item type

| Type | Ready when | Done when | Enforced by |
|---|---|---|---|
| Epic | Problem and outcome stated; success measure; out-of-scope listed | All features done; measure checked; human accepts | human |
| Feature | Outcome one line; split into stories | All stories done; overview line updated; human accepts | human |
| Story | See stage table | Tasks done; every review passed; no open findings; human approves, dev lands | schema/guard + human |
| Spike | Question, time-box, decision it feeds | Answer + evidence recorded; follow-up stories listed for a human to file; no production code | reviewer |
| Task | Story in-progress; test plan covers its AC; `scope` set; deps satisfied | Below | schema/guard + reviewer |
| Finding | Location, failure scenario, fix hint | Fixed and re-reviewed by owning reviewer | reviewer |

Task Done:
- Failing test first, then passing. Refactor-first task: existing tests green before and after, unchanged.
- Full suite green; build clean, no new warnings.
- Diff inside `scope`; no stubs, TODOs or fake paths.
- Commit message carries the work item ID.
- Merged into the story branch by the workflow: the task waits in `merging` and is done only when the merged tree passes the full suite.

## Story by stage

| Stage | Ready (input) | Done (output) |
|---|---|---|
| backlog → definition-review → defined | Raw ask, non-empty | Description, use cases, AC in formats below; no tech terms |
| defined → design-review → architected | Use cases INVEST; AC checkable | Technical direction; tasks with `scope`; ≥ 1 code-review and security-review child |
| architected → plan-review → test-planned | TD covers every AC | Test plan: every use case and AC traced; every case names its task |
| test-planned → in-progress | Test plan traces to task AC | Dev starts story |

Each producer stage ends in a review state; the spec-reviewer checks its Done column.

## Formats

**Technical direction**
- `Summary:` ≤ 5 bullets
- Components changed: table `component | change | reuses`
- Structure fit: table `component | verdict | reason`. Verdict `extends`, `refactor first` (names the task) or follow-up (names the filed story). Reason cites counts: existing special cases, call paths of the rule
- Contracts: interfaces and signatures only
- Risks / open decisions: bullets
- Tasks: table `task | scope | deps | covers AC`

**Test plan**
- `Summary:` counts and gaps
- Traceability: table `use case/AC | test case | task`
- Non-functional: bullets (boundary, negative path, idempotency, untrusted input — only when TD implies)
