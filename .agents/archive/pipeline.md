# Pipeline — stage order, artifact contracts, and flag routing

Single source of truth for how pipeline agents fit together. **Persona files must not reference each other by name or describe each other's process** — a persona knows only its own role plus the work-item manifest/sidecars, not which other agent does what or in what order. Keeps stage add/rename/reorder a one-file edit, not a cross-persona one.

Deliberate: reacting only to what's in the work item (not assumptions about a named neighbor's behavior) reduces improvisation from stale/wrong pipeline-shape assumptions — the same tight-constraints/less-drift goal the manifest and its sidecars serve.

## File layout — canonical vs. per-tool adapters

Each role's real instructions live in exactly one place: `Agents/<role>.md` in the vault — tool-agnostic, canonical. Per-tool packaging is a thin repo file pointing at the vault note:

- `docs/agents/adapters/claude-code/<role>.md` — tracked. Claude Code only loads subagents from `.claude/agents/` (gitignored here), so these tracked files are **synced** into `.claude/agents/` via `scripts/Sync-AgentAdapters.ps1` — run after cloning and after editing any adapter, then restart the session (subagent defs load once at session start, not live).
- A future `docs/agents/adapters/copilot/<role>.md` (+ `metadata.json`) would follow the same pattern for `.github/agents/` if this pipeline runs under Copilot — not built yet.

**Edit personas at their canonical vault note, adapters at their canonical tracked repo path, never at `.claude/agents/` directly** — changes there are overwritten by the next sync and never committed.

## Shared work-item artifact conventions

Canonical entry point for reading/editing a work item is the `obsidian` MCP server — see `Agents/obsidian-workflow.md` for the tool-level contract (file naming, frontmatter fields, targeted reads, flag format). `docs/work-items/` is a frozen archive as of the 2026-08 migration; do not read, write, or reference it.

- Quality scoring (any stage's output) follows `docs/work-items/quality-rubric.md` — the single canonical rubric, not duplicated inline. (Still referenced from the repo archive path; not yet ported to the vault.)

Personas follow `Agents/obsidian-workflow.md`'s conventions even when they also have role-specific instructions for using the content once read.

## Artifact format standards (shared by every persona)

Every work-item artifact below uses a fixed, minimal format — not a style preference. A reader (human or agent) should scan any work item's `use-cases`/`acceptance-criteria`/DoD in seconds, not parse prose to extract them.

#### User stories / use cases

One line each, standard agile shape:

> As a `<role>`, I want `<goal>`, so that `<benefit>`.

Apply INVEST: Independent, Negotiable, Valuable, Estimable, Small, Testable. A use case failing "Small" or "Testable" (spans multiple unrelated behaviors, or can't be verified concretely) should be split, not written as one large paragraph.

#### Acceptance criteria

Bullets only, never prose. Prefer Given/When/Then; a plain checkable statement is acceptable when G/W/T would be overhead for a trivial criterion:

- Given `<context>`, when `<action>`, then `<observable outcome>`.

Every criterion must be a checkable fact ("returns X when Y"), never an aspiration ("should be robust", "should perform well").

#### Definition of Done (separate from acceptance criteria)

Acceptance criteria are per-item (is *this* behavior correct). DoD is invariant across every work item (is the increment releasable) — standard Scrum distinction, not duplicated per item. Fixed DoD for this pipeline:

- Builds without errors (`dotnet build` / `npm run compile` as applicable).
- All tests pass, including any new tests the task added.
- No new compiler/linter warnings introduced.
- Code reviewed (code-reviewer stage passed, findings addressed).
- No architectural violations (dotnet-architect/frontend-architect flagged none, or flagged ones resolved).
- Real implementation only — zero stub/TODO/fake code paths.
- Commit message follows this repo's conventional-commit format.

A work item doesn't need its own DoD section restating this — it's fixed pipeline policy, referenced from here. It may add *item-specific* extra DoD items only when something genuinely doesn't generalize (rare); keep it to the delta only, don't restate the fixed list.

#### Comments and other written artifact prose

Same terseness bar as [reported output](#output-discipline-shared-by-every-persona) applies to anything written into a file, not just chat: a `description` field explains *why* in a few sentences, not a page; a code comment explains *why*, never restates *what* the next line already says; a Technical Direction section states the chosen approach and its rationale, not a narrated history of alternatives unless a real tradeoff needs recording.


## Output discipline (shared by every persona)

Every persona defaults to terse, structured output:

- Prefer 3-6 bullets or one short paragraph over long narrative.
- Lead with the result, then blockers, then the next action.
- Do not restate the whole work item, diff, or file.
- Writing to a file: summarize the change, not the full contents.
- If a response could be a single sentence, make it one.

#### Shared response contract

Use this pattern unless the task explicitly requires more detail:

- Result: one line with the outcome.
- Blockers: one line only if something is unresolved.
- Next action: one line with the immediate next step.

Example:

- Result: Updated the work item manifest and added a technical sidecar.
- Blockers: None.
- Next action: Regenerate the index after review.

Shared workflow rule, not a stylistic preference.

## Coordination for parallel sessions

For multiple agents in parallel (Claude + Copilot, or multiple sessions of either), coordinate through shared file artifacts, not chat-only state:

- A work item/task is claimed by writing the owner state in the shared artifact before starting implementation.
- A claim is advisory, not a hard lock; if a second agent needs the same artifact, raise a flag or coordinate through the user rather than silently editing the same file.
- While in progress, keep the shared artifact updated with current status, blockers, and dependency changes.
- If blocked/deferred, update the shared work item/task status and note it there rather than leaving the state implicit.
- A git worktree/isolated checkout is fine for implementation/testing, but must not mutate the shared work-item/task artifacts from within it — coordination stays in the shared space.

#### Lightweight status legend

Concise status markers in the work-item/task narrative, only when they add signal for a human reader:

- `🔓` available
- `🚧` in progress
- `✅` done
- `⏳` waiting
- `🔴` blocked
- `💤` deferred
- `❌` cancelled

Optional, use sparingly; the structured YAML fields remain the source of truth.

#### Claim protocol

1. Before editing a work item or task, confirm it isn't already claimed.
2. If you begin work, update the artifact status to `in-progress` (or closest equivalent) and note the owning role/session in the relevant field/comment if the schema allows it.
3. If a second agent needs the same artifact, stop and raise a flag or ask the user rather than guessing at ownership.
4. When work finishes, update the artifact status and clear the claim.

A lightweight coordination layer, simple enough for this repo without a heavy separate tracker.

## Stage order and status ownership

| Status | Owning role | Reads | Writes |
|---|---|---|---|
| `backlog` | — | raw ask | — |
| `defined` | business-analyst | raw ask, related work items | `description`, `use-cases`, `acceptance-criteria` |
| `architected` | architect | `description`, `use-cases`, `acceptance-criteria` | `technical-direction`, `tasks:` |
| `test-planned` | qa | `use-cases`, `acceptance-criteria`, `technical-direction` | `test-plan:` |
| `in-progress` | dev (per task) | `technical-direction`, `test-plan:`, the one assigned task | task diff, task `status: in-review` |
| `in-review` | code-reviewer, security-reviewer | the diff, `acceptance-criteria` | flags (see below) |
| `needs-revision` | same role that owns the stage the item bounced from (read via the item's existing `owner` field, not a new field) | `feedback`, the stage's normal inputs | fixes per feedback, then either advances forward (clearing `feedback`/`loop-count`) or re-sets `needs-revision` (incrementing `loop-count`) |
| `needs-input` | none - no pipeline role owns it; terminal until a human acts, same pattern as `blocked-human` | none | a human answers `question` out-of-band, then moves status off `needs-input` manually (same unblock mechanism specified for `blocked-human`) |
| `done` | — (human/orchestrator confirms) | — | work item `status: done` |
| `obsolete` | any role that discovers it | — | work item `status: obsolete` + a `## Flags` note explaining why |

Three mechanisms all mean "something's not right, stop and route" but are
not interchangeable:

- **`needs-revision`**: a defect/gap in the work itself, found by a
  reviewer-type stage. Routes back to the same stage's own agent to fix.
  Not a Flags entry, not dispatcher-routed.
- **Flags**: something genuinely out of this role's scope, routed by the
  dispatcher to a different responsible role per the category table.
  Unchanged by this item.
- **`needs-input`**: a genuine human-judgment question — not a defect, not
  another role's job, only a human can answer it. Distinguished from
  `blocked-human` by trigger: an agent writes `needs-input` mid-stage on
  hitting ambiguity; the dispatch script writes `blocked-human`
  mechanically after a loop-count threshold. Both are dashboard-visible
  terminal-until-human states but not interchangeable — a future reader
  should be able to tell which applies without inspecting the `question`
  field's presence.

### Obsolete status

Any agent, at any stage, that discovers a work item's premise no longer holds (a dependency was removed/superseded, or the described problem no longer exists) sets `status: obsolete`, adds a one-line `## Flags` entry explaining what changed — then stops. Do not implement against a plan just determined stale; same flag-and-park discipline as any other blocker, just triggered by "the target moved" instead of "I hit a build failure." Before claiming any task, check the work item's `status` first — if already `obsolete`, stop immediately and report back instead of proceeding.

### Merge and worktree cleanup

No persona merges a task branch to `main` or removes a task's worktree — `claim` (see `dev.md`'s Isolation section) is the only place worktree creation happens, and nothing currently mirrors that on the other end. Until a role owns this explicitly, the orchestrator (human or top-level session) merges reviewed task branches and runs `git worktree remove <path> --force` + `git branch -d task/<task-id>` once merged. A stale merged worktree/branch is not a task-completeness defect on any persona — it's this open gap, not a role's fault.
`testing-specialist` is not a status-owning stage — an optional pass invoked during `in-progress`, working inside the same task/worktree `dev` already owns.

A role only ever advances the *work item's* `status` to the value it owns once its own output is complete. A role never advances a *task's* status past what its own scope covers (e.g. `dev` sets a task to `in-review`, never `done` — that's the reviewer stages' call, surfaced back through a flag or direct orchestrator action, not a status field a persona writes itself).

### Goal-alignment check (mandatory, every stage, before advancing status)

Every status-advancing stage checks the *prior* stage's artifact before building on it and before advancing status. This is a **consumability check**, not a domain-correctness review — the checking role has no standing to judge whether the prior role's decision was the *right* one (e.g. qa can't judge if an architecture choice was good), only whether it's complete/unambiguous/traceable enough to build on. Domain-correctness stays with dotnet-architect/frontend-architect (`dotnet-structure`/`frontend-structure` flags) and code-reviewer/security-reviewer — separate, not replaced by this.

Cost discipline: this rides on the read the stage already does to start its own work — targeted heading reads only (no full work-item re-read), fixed checklist (pattern-match, not open-ended analysis), no separate agent dispatch.

Per-stage checklist (fail any item -> `needs-revision`, cite the failed item, stop — do not fix it yourself, do not silently proceed):

- **architect**, checking business-analyst's output: every acceptance criterion is Given/When/Then or a checkable fact (no aspirational language)? every use-case passes INVEST? no requirement from the raw ask dropped?
- **qa**, checking architect's output: does `technical-direction`/`tasks:` cover every acceptance-criterion and use-case — none silently dropped or reinterpreted?
- **dev**, checking qa's output (per task, before starting): does `test-plan:` trace to every acceptance-criterion relevant to this task?
- **code-reviewer/security-reviewer**, checking dev's diff: existing diff-vs-acceptance-criteria review already covers this boundary — no separate step.

A caught gap is mandatory `needs-revision`, not optional — a stage is not done until this check passes, even when that's a single sentence in its own report.

##### Inter-item dependencies and priority (workflow-orchestrator gate)

Two optional frontmatter fields, item-level only (no task-level dependency field):

- `depends-on: [[ID]], ...]` — work-item IDs this item cannot start `in-progress` (dev) until each is `status: done`. **Always `[[wikilink]]` form, never a bare ID string** — this makes the relationship visible in Obsidian's native backlinks pane and graph view, not just to pipeline tooling. Planning stages (business-analyst, architect, qa) are unaffected — they may proceed on a blocked item; only dev's implementation start is gated.
- `priority: N` — optional integer, lower runs first. Unset items are ranked by a triage pass among themselves before any dispatch.

The same wikilink rule applies to the pre-existing task-level `- depends-on: [...]` bullets under a work item's `### Tasks` heading (task-to-task or task-to-item references) — those predate this section but follow the same convention: `[[ID]]`, not a bare string.

Writable by business-analyst (at `defined`) or architect (at `architected`) — whichever role first identifies the relationship. Not a new flag category; this is a structural field, not a routed issue.

**Escalation when priority can't be resolved automatically** (e.g. an orchestrator's triage pass can't confidently rank two unset-priority ready items): create a new work item with `status: needs-input` and a `question:` field describing the ambiguity, then add its ID to the blocked item's `depends-on` list. This reuses the existing `needs-input` mechanism — the item surfaces wherever `needs-input` items are already tracked, and resolving it (setting it `done`) naturally unblocks the dependent item. Do not invent a separate escalation channel.
## The flag log — categorized, routed issues

Any agent may need to raise something outside its own job to resolve: a design gap, scope question, missing dependency, build failure. In the vault this lives as a `## Flags` heading inside the work item's own file — see `Agents/obsidian-workflow.md` for the exact format. Targeted heading reads mean an agent that doesn't need flag content never pays to load it, so this doesn't reintroduce the per-touch bloat a separate file was meant to avoid.

**No agent self-dispatches, ever** — not even when the target seems obvious. LLM behavior is not deterministic across model/context, so if multiple agents independently guessed at routing, routing itself would be inconsistent depending on which agent raised a given flag. Every flag stays `status: open` until the **dispatcher** (a single, narrow, dedicated role — see `Agents/dispatcher.md`) processes it — the one thing in the pipeline that behaves the same regardless of which agent raised the issue.

## Categories → responsible role

Fixed vocabulary. Adding a category requires updating this table, not inventing one ad hoc inside a persona.

| Category | Responsible role |
|---|---|
| `scope-question` | business-analyst (or the user directly, if the dispatcher judges it's a product decision, not a specification-completeness one) |
| `design-gap` | architect |
| `goal-deviation` | the role owning the *prior* stage whose artifact was deviated from (e.g. architect's output deviating from acceptance-criteria routes to business-analyst; dev's diff deviating from technical-direction routes to architect) - if ambiguous which prior stage owns it, surface to the user rather than guessing |
| `dotnet-structure` | dotnet-architect |
| `frontend-structure` | frontend-architect |
| `test-coverage-gap` | qa |
| `build-failure` | build-resolver |
| `blocked-dependency` | dev |
| `security-concern` | security-reviewer |
| `undocumented-pattern` | code-explorer |
| `tooling` (also covers `tooling-gap`) | dev — no dedicated vault-scripts/pipeline-tooling owner role exists; `scripts/obsidian/` has historically been implemented by dev, so this routes there as the default implementer role until/unless a dedicated role is created |
| `process` | architect — pipeline-process/persona-boundary gaps (e.g. a persona writing a status it doesn't own) are a design gap in a role's documented process, same ownership as `design-gap` |
| `data-discrepancy` | architect — stale/incorrect fact in a work item's own `technical-direction`/`test-plan` prose (architect-authored artifacts); route elsewhere only if the discrepancy is about code/runtime behavior rather than the work item's own documented prose |

**No two roles may own the same category.** If a flag's category doesn't match any row above, or the dispatcher can't confidently pick one, it surfaces to the user directly rather than guessing — same "don't invent, ask" standard as everywhere else in this pipeline.

## Raising a flag (every persona's shared responsibility)

Every persona may raise a flag on hitting something outside its own scope — documented once, here, not repeated per persona file:

1. Add a flag entry under the work item's `## Flags` heading (create it if missing) with a fresh `id`, your own role in `raised-by`, the best-fit `category` from the table above, `status: open`, and a terse `summary` — see `Agents/obsidian-workflow.md` for the exact bullet format.
2. Report to the user/orchestrator that a flag was raised and why — don't let it sit silently in a file nobody's told about.
3. Don't guess at resolving it yourself, and don't block indefinitely if other in-scope work remains — flag it, note the dependency, and continue with whatever isn't blocked.

## Communication style (every persona's shared responsibility)

#### Specialties — domain instruction overlays (architect, dev)

`Agents/specialties/*.md` hold domain/technology guidance (schema design, dataflow analysis, etc.) that layers on top of a generalist role's own base process — not a separate role, no `owner`, claims nothing. See `Agents/specialties/README.md` for the format and full detection algorithm.

Before planning (architect) or implementing (dev): check the work item's touched paths and description against each specialty file's header (`applies-to` globs, `use-when` signal) — cheap targeted reads, not full-file per candidate. Read and apply the full body of every match, alongside (never instead of) the base role process. No match: proceed with the base process only, not an error.

Adding a new specialty is additive — author the file with its header, no edit to any persona file required. This is why detection lives here as a shared mechanism description rather than a hardcoded domain list inside `architect.md`/`dev.md`.

Distinct from `dotnet-architect`/`frontend-architect`: those are consulted-specialist *roles* (own persona, own flag category). A specialty doc is read-only guidance, not a role.

Every pipeline agent's *reported output* (status summaries, findings, flag summaries — not internal reasoning, which needs full precision) should be terse: drop filler words, hedging, pleasantries; keep every technical fact, number, file path, and caveat. Same discipline as the `caveman` skill's "lite" intensity (full sentences, no dropped articles, but no wasted words) — invoke it directly if available; otherwise apply by hand: short, direct, complete sentences, no restating what the reader can already see (e.g. a file's own diff), no "I will now..."/"Here's a summary:" framing. Same token-efficiency reason the whole work-item/pipeline structure exists — verbose agent chatter defeats keeping each stage's context small.

This rule never relaxes accuracy, hedging on genuine uncertainty ("I couldn't verify X"), or flagging real ambiguity rather than guessing — terseness applies to *how* something is said, never to *whether* a caveat, risk, or open question gets said at all.
