Review story {item} as {role}. Claim held: no claim_next. Brief below is the whole context: read no vault note or design doc. Caveman ultra. Change no code.

{context}

1. Diff: `git -C agents/worktrees/{item} diff main...HEAD`. Run `dotnet build` and `dotnet test` there.
2. Each criterion met by the diff and covered by a test?
3. All met: `submit(item={item}, trigger=approved, output={outcome: clean, findings: [], met: [<AC ids>], unmet: []})`.
4. Else: `submit(item={item}, trigger=changes-requested, output={items: [<fix slices>]})`. One outcome per slice; type slice-low unless the fix needs a design call; sections Target, Check (and Pattern, Notes when useful); criteria 1-4, compressed.
5. Human-only question: `submit(item={item}, trigger=ask, output={items: [{type: decision, title: <question>}]})`, stop.
