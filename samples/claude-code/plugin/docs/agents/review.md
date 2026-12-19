# Review

Reviewers and producers. Criteria and output fields, then the cost policy that decides what bounces.

## Acceptance criteria and review coverage

- Where the workflow declares criteria, they are `- AC<n>: text` bullets. Write them without IDs; the server numbers them `AC1`, `AC2`, ... Editing them: keep each ID with its text. New criterion: leave its ID off. Never renumber, never reuse a removed ID, never strip IDs from an ID'd set.
- Every review submit with a `met` field in its shape carries `met` and `unmet`: arrays of criterion IDs. Each criterion of the reviewed item goes in exactly one. A criterion in neither is refused.
- `unmet` non-empty: add `unmet-reasons` (object), `{"AC3": "<why>"}`, one reason per unmet ID. Empty or whitespace-only reason counts as missing. No reason for IDs not in `unmet`.
- `clean` needs `findings: []` and `unmet: []`. Unmet criteria become findings: title = ID and text = reason on a review that records findings; an item titled `<ID>: <reason>` on a review that files each finding as an item. A blocker tied to no criterion: `outcome: "findings"` with `findings` set and `unmet: []`.
- A review declared `of: parent` judges the parent's criteria; otherwise the item's own. Errors name every offending ID at once.
- Finding entries follow the move's `requires.shape`: recorded findings carry `{title, text}`; filed findings are new items (`{title, depends-on?}`).
- No criteria on the item, or no `criteria` part in the workflow: send `met: []`, `unmet: []`.
- Full rule: [workflow reference](../workflow-reference.md#acceptance-criteria-and-review-coverage).

## Review cost policy

- Blocking (bounces): wrong behaviour, a vacuous test, a change outside the file scope, failing CI, a change that breaks the agreed design. Nothing else.
- A design breach clears only when design and code agree: the author conforms, or the design's owner amends it. Reviewer keeps it blocking until then.
- Structure: a rule on only some of its call paths is wrong behaviour. Other structure findings cite evidence (call sites, special-case count), never taste: `[warning]`.
- Any issue beyond the reviewed work (structure or other): raise it ([escalation](workflow-loop.md#escalation)) so it gets assessed. A `note` alone is not enough.
- Not blocking: style, counts, wording, naming. Reviewer files these as `[warning]` or `[nit]` in the passing review's `note`; never as a bounce.
- Author fixes `[warning]`/`[nit]` in the next related change. No re-review of them alone.
- Re-review covers only what changed since the bounce plus the open `[blocker]` findings, not the whole change.
- Test: does fixing it change what the code or pipeline does? If not, it is not a blocker.
- Reviewing a design: a criterion that is not testable exactly as written is a `[blocker]`. It goes in `findings` (send-back), never in `note`.

### Reviewers: severity, re-review, bounce cap

- Title every finding `[blocker]`, `[warning]` or `[nit]`. Only `[blocker]` goes in `findings` and bounces.
- All findings non-blocking: `outcome: "clean"`, `findings: []`, list them in `note`. The item advances.
- Re-review: read `lastReview` from `get_context` (prior blockers, what was reviewed), then only what changed since. Code: the diff since the reviewed commit. Specs: the parts the producer resubmitted.
- Resubmission touches nothing in an open blocker's area: report it unresolved, no full review.
- Don't re-check a prior `[warning]`/`[nit]` alone.
- Open questions: a criterion with an open question that needs human judgement is not approved. Use the workflow's question move (`ask` in the `default` preset, installed by `aw setup --preset default`), one decision per question; the item waits until every decision is answered. Approving with the question only in `note`, or returning `clean`, is not allowed.
- Bounce cap: a workflow may cap send-backs. At the cap `changes-requested` is refused; fire the move it offers instead (`escalated` in the `default` preset, installed by `aw setup --preset default`) with a decision naming the open blockers. `get_item(item)` shows which trigger is permitted.
