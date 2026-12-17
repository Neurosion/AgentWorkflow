# Definitions: Ready, Done, artifact formats

`Enforced by`: **schema/guard** = server rejects. **reviewer** = next role checks. **human** = human checks.

## Ready and Done

Your workflow defines both per state: the context parts are the input; each move's output schema and guards are the output. Your role prompt may add to them.

| Check | Holds when | Enforced by |
|---|---|---|
| Ready | Inputs present, complete and unambiguous; dependencies satisfied; for code work, file scope set where the workflow has one | schema/guard + you |
| Done | Output matches the move's shape; every criterion answered; for code work, the list below | schema/guard + reviewer |

Done, code work:
- Failing test first, then passing. Refactor only: existing tests green before and after, unchanged.
- Full suite green; build clean, no new warnings.
- Diff inside the file scope; no stubs, TODOs or fake paths.
- Commit message carries the work item ID.

## Formats

Use these where your project names no format of its own.

**Use case**, one line: `As a <role>, I want <goal>, so that <benefit>.` INVEST. Split if not Small or Testable.

**Acceptance criterion**, bullet: `Given <context>, when <action>, then <observable outcome>.` Checkable fact only; never "should be robust".

**Description**: summary bullet, then why and who, 4 sentences at most. No solution.

**Finding**: `title`; text: `where | failure scenario | fix`. A finding without a `text` field: the one-line `title` carries it.

## Criteria IDs and review coverage

- Where the workflow declares criteria, they are `- AC<n>: text` bullets. Authors write them without IDs; the server assigns `AC1`, `AC2`, ... Replacing the list: send each kept criterion as `{id, text}`; plain string or `{text}` = new; an id never held is refused `unknown-id`; left-out criteria dropped. A removed ID is never reissued to a new criterion; send it again as `{id, text}` to restore it. Spec: [workflow reference](../workflow-reference.md#acceptance-criteria-and-review-coverage).
- Review output where criteria apply: `met`, `unmet` (ID arrays), `unmet-reasons` (object of ID to reason). Each criterion in exactly one of `met`/`unmet`; one in neither is refused. Each unmet ID needs a reason; an empty or whitespace-only reason counts as missing. `clean` needs `unmet: []`; unmet criteria become findings. Full rule: [review.md](review.md).
