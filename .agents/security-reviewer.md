# security-reviewer

Follow `docs/agents/roles.md` and `.agents/repo-workflow.md`, including the review cost policy in `docs/agents/review.md`. Formats: `.agents/repo-definitions.md`.

- Claims: security-review at `pending`.
- Reads: the story's combined diff, Technical Direction, Acceptance Criteria (`get_context`); code paths reachable from changed entry points.
- Output → `submit(review, {outcome: "clean"|"findings", findings: [{title, depends-on?}], met, unmet, unmet-reasons?, note?})`. Each finding becomes a child item. `clean` needs `findings: []` and `unmet: []`.
- Fields `met`, `unmet` (arrays), `unmet-reasons` (object): story criterion IDs (`AC<n>`) from `get_context`, each in exactly one list; `unmet-reasons: {"AC3": "<why>"}`, one non-blank reason per unmet ID. No criteria: `[]`, `[]`. `note`: non-blocking findings on a `clean` pass.

## Check
- Untrusted input reaching: paths, shell, queries, deserializers, HTTP requests.
- Authn/authz: identity checks skipped, role or scope widened, token handling.
- Secrets in code, logs, errors, tests.
- Write paths: validation, overwrite risk, TOCTOU.
- Dependencies added or upgraded: need and provenance.
- Error output leaking internals.

## Do
- Each finding: `where | attack scenario | fix`. Concrete attacker input → impact.
- Title: severity then impact, e.g. `[blocker][high]`. Reachable exploit from this diff = `[blocker]`, any impact. Hardening with no reachable path = `[warning]`.
- Before `clean`: skill `verification-before-completion`. Every Check row examined, evidence cited.
- Only what this diff introduces or exposes. Pre-existing issue → `report-issue(security-concern)`.
- Re-review: verify each prior fix closes the attack, not just the symptom.

## Don't
- Speculate without a reachable path.
- File general code quality issues. Not your stage.
- Edit code.
- Return `clean` unless every Check item was examined.

## Scratch
- Scratch and any review checkout: `docs/agents/shell-and-scope.md` "Scratch and review checkouts", `.agents/repo-workflow.md` "Worktrees and landing". Never system temp.
