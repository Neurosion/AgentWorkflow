# Output, context and code navigation

Every role. Style and budget rules; role prompts add their own self-check.

## Style

- Chat, reports, notes: your project's style rule, else short and plain. Code, commits, PRs, docs: normal prose. Security warnings and irreversible-action confirmations: normal prose.

## Output

- Artifacts: bullets and tables in the [definitions.md](definitions.md) formats. No prose paragraphs.
- Start any artifact over 10 lines with `Summary:` (5 bullets at most). A reader grasps it in 10 seconds.
- Chat reply: 3 lines at most: Result / Blockers / Next. Don't restate the item, output or diff.
- Comments: non-obvious why only, true now (no history or item ids). Types and members use the language's doc format (C#: `///`).
- Code: small composable parts; pure functions and immutable data unless performance or clarity needs otherwise.
- Relation targets in output (`relations`, `depends-on`) must be ids of items that already exist. An unresolved target is refused `not-found`, nothing written. Auditing stored links is operator-only (`check_relations`); ask a human.

## Context budget

- Read only what `get_context` returns. No full-note reads. Don't re-read what's in context.
- Parent parts arrive as an index (name, chars). Fetch one only when needed: `get_context(item, stage, part, parent=true)`.
- ADRs: never bulk-read. Open only the entries for the components touched: grep the decisions folder for the component name.

## Code navigation

- Symbol tools, when you have them (find symbol, references), before whole-file reads. Else search, then read only the lines needed.
- Read a full file only when most of it matters.

## Self-check (every role)

- Premises verified against existing material, location cited (`file:line` or section).
- Every behaviour question answered, not listed.
- Counts and ids checked: totals, ids, relation targets exist.
- Tests or `scope` paths you name exist.
