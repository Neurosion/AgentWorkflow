# Specialties — domain instruction overlays

Not personas. A specialty doc is domain/technology guidance a generalist role (`architect`, `dev`, others as adopted) layers on top of its own base process from `Agents/<role>.md` — same relationship a Copilot scoped-instructions file (`applyTo` glob) has to the agent using it, adapted from `adv-agents/skills/agent-setup/data/instructions/*` for this vault-based pipeline.

Distinct from `dotnet-architect`/`frontend-architect`: those are separate consulted-specialist *roles* (their own persona, own subagent, own flag-routing category). A specialty doc is not a role — it has no `owner`, claims nothing, advances no status. It's read-only guidance the role already doing the work consults mid-process.

## Format

Each specialty is one file, `Agents/specialties/<name>.md`, with a small frontmatter-equivalent header (this vault has no YAML frontmatter convention for these, so a leading fenced block instead):

```
---
applies-to: <comma-separated path globs, e.g. "data/rules/**,**/*.yaml">
use-when: <one-line "use when..." signal, matches Copilot applyTo instruction-file convention>
category: domain | work-process
priority: <integer, higher = applied/considered later, i.e. wins on conflict>
merge: replace | append | skip
---
```

followed by the actual guidance body (rules, conventions, worked examples — same weight as `Agents/dotnet-architect.md`'s "Architecture rules for this project" section, just not tied to a dedicated role).

**`category`** — `domain` (subject-matter expertise: schema design, dataflow analysis, a specific industry) or `work-process` (how work gets done: TDD-strict mode, spike/prototype mode). Mirrors the domain-vs-work-process split that AgentStack's `config/agent_templates.yaml` template catalog uses (`category: domain` vs `category: work-process`) — adopted from there since it's the exact distinction this vault's specialties will eventually need once a work-process specialty is authored (none exist yet; both current specialties are `domain`).

**`priority`** — resolves order when 2+ specialties match the same work item. Higher priority is read/applied later, so it wins where two specialties' guidance would otherwise conflict on the same concern. Default `5` if omitted. Reserve `10` for a specialty meant to fully override a base concern (rare — most specialties add to, not replace, base guidance).

**`merge`** — how this specialty's guidance combines with the base role process (`Agents/<role>.md`) and with any other matched specialty, on any concern the two actually overlap on:
- `append` (most common) — guidance adds to the base process / other matched specialties; no removal or override, just additional constraints/steps.
- `replace` — this specialty's guidance on an overlapping concern supersedes the other's; used when a specialty is a genuine substitute for part of the default approach (e.g. a from-scratch domain vocabulary that isn't an extension of the base one).
- `skip` — apply this specialty's guidance only where the base process / higher-priority specialty didn't already cover the same concern; never overrides.

Both current specialties (`schema-design.md`, `dataflow-analysis.md`) are `merge: append`, `category: domain` — they add constraints, they don't replace any part of `architect.md`/`dev.md`'s base process. This is expected to be the common case; `replace` and `skip` exist for when it isn't.

## Detection (self-describing — no persona edit needed per new specialty)

Before planning (`architect`) or implementing (`dev`), check the work item's touched paths (`technical-direction`, task file list, or the raw ask if paths aren't yet known) and its `description` against every file under `Agents/specialties/`:

1. List `Agents/specialties/*.md` (excluding this README).
2. For each, read its header only (`applies-to` globs + `use-when` line) — cheap, targeted, not a full-file read per candidate.
3. A specialty applies if its `applies-to` glob matches a touched/expected path, OR its `use-when` signal clearly matches the work item's own description/domain (e.g. "designing a YAML schema" matches schema-design's `use-when` even before any file exists).
4. Read the full body of every matching specialty doc before finalizing technical-direction / before implementing. Apply its guidance alongside — never instead of — the base role process in `Agents/<role>.md`.
5. No match: proceed with the base role process only. Not an error, not a flag.

Adding a new specialty is additive: author `Agents/specialties/<name>.md` with the header, done. No edit to `architect.md`/`dev.md`/`pipeline.md` required — this is exactly why detection reads the directory rather than the persona hardcoding a domain list.

## Current specialties

#### Precedence when a specialty and the base persona conflict

Base rule: specialty overrides base on domain-specific mechanics (e.g. dataflow-analysis.md's nested `dataflow.taint` structure overrides any flatter shape the base persona might otherwise default to). Base persona overrides specialty on process/procedure (claim protocol, status ownership, flag routing, output discipline) — a specialty never redefines how work gets claimed or advanced. If a specialty doc seems to require overriding process rather than domain mechanics, that's a `process` flag (per `pipeline.md`'s category table), not a silent override.

Within domain mechanics, use each matched specialty's own `merge`/`priority` header fields to resolve an actual conflict:

- Apply matched specialties in ascending `priority` order (lower first) — a higher-priority specialty's guidance is what's still standing when two disagree on the same concern.
- `merge: append` (the common case) — no conflict to resolve, guidance stacks.
- `merge: replace` — this specialty's guidance on the overlapping concern wins outright over a lower-priority match or the base default.
- `merge: skip` — apply only to concerns not already covered by a higher-priority match or the base process; never overrides.

Two specialties matching the exact same concern with the same priority and both set to `replace` is a genuine authoring conflict — flag it (`process` category) rather than guessing which wins.
