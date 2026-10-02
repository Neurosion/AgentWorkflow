# Definitions — DoR, DoD, artifact formats

`Enforced by`: **schema/guard** = server rejects. **reviewer** = next role checks. **human** = human checks.
Types not in the sample workflow (epic, feature, spike) are convention until added to a workflow YAML.

## Ready / Done by work item type

| Type | Ready when | Done when | Enforced by |
|---|---|---|---|
| Epic | Problem and outcome stated; success measure; out-of-scope listed | All features done; measure checked; human accepts | human |
| Feature | Outcome one line; split into stories | All stories done; overview line updated; human accepts | human |
| Story | See stage table | Tasks done; every review passed; no open findings; human approves | schema/guard + human |
| Spike | Question, time-box, decision it feeds | Answer + evidence recorded; follow-up stories filed; no production code | reviewer |
| Task | Story in-progress; test plan covers its AC; `scope` set; deps satisfied | Below | schema/guard + reviewer |
| Finding | Location, failure scenario, fix hint | Fixed and re-reviewed by owning reviewer | reviewer |

Task Done:
- Failing test first, then passing.
- Full suite green; build clean, no new warnings.
- Diff inside `scope`; no stubs, TODOs or fake paths.
- Commit message carries the work item ID.

## Story by stage

| Stage | Ready (input) | Done (output) |
|---|---|---|
| backlog → defined | Raw ask, non-empty | Description, use cases, AC in formats below; no tech terms |
| defined → architected | Use cases INVEST; AC checkable | Technical direction; tasks with `scope`; ≥ 1 code-review and security-review child |
| architected → test-planned | TD covers every AC | Test plan: every use case and AC traced; every case names its task |
| test-planned → in-progress | Test plan traces to task AC | Human or dev starts story |

## Formats

**Use case** — one line: `As a <role>, I want <goal>, so that <benefit>.` INVEST. Split if not Small or Testable.

**Acceptance criterion** — bullet: `Given <context>, when <action>, then <observable outcome>.` Checkable fact only; never "should be robust".

**Description** — Summary bullet, then why and who, ≤ 4 sentences. No solution.

**Technical direction**
- `Summary:` ≤ 5 bullets
- Components changed: table `component | change | reuses`
- Contracts: interfaces and signatures only
- Risks / open decisions: bullets
- Tasks: table `task | scope | deps | covers AC`

**Test plan**
- `Summary:` counts and gaps
- Traceability: table `use case/AC | test case | task`
- Non-functional: bullets (boundary, negative path, idempotency, untrusted input — only when TD implies)

**Finding** — `title`; text: `where | failure scenario | fix`.
