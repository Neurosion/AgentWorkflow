# Work item workflow

Obsidian is used for work item management.

Interact via:
- Scripts
- MCP — only use when scripts are insufficient

Process is Kanban.

### Work Item Identity

Format: {Project-Type-Number}
Project: Project code
Type:
  Feature - FEAT
  User Story - US
  Task - TASK
Number: numeric incremental identifier, starting with 1.

**CodeAnalyzer's project code is `CA`.** New CodeAnalyzer work items use `CA-NNN` (no `Type` segment, matching this repo's existing plain-numeric style — same as the legacy `WI-NNN` series below, just a new prefix). Continue the shared counter: the next id is whatever number follows the highest existing `WI-NNN`/`CA-NNN` id at filing time (do not restart at 1).

**Existing `WI-NNN` items (WI-001 through WI-079) are not renamed or renumbered.** `WI-` was this repo's de facto project code before `CA` was adopted (2026-09-16) — it stays valid on those files permanently. Do not retroactively rewrite old ids, cross-references, or backlinks. Only newly filed work items use `CA-`.

Other repos keep their own project codes under this same vault (e.g. ArchitectureDSL uses `ADSL-US-NNN`, AgentWorkflow uses `AGENTWF-US-NNN`) — `CA` applies to CodeAnalyzer only, not imposed elsewhere.

### `scripts/obsidian/` toolkit — prefer over raw MCP calls

| Alias | Full script | Args | Does |
|---|---|---|---|
| `claim` | `Claim-WorkItem.ps1` | `<role> [task-id] [statuses]` | No id: claims next eligible item, creates worktree (dev only), prints id. With id: resumes existing worktree. |
| `advance` | `Advance-WorkItem.ps1` | `<id> <status>` | Sets `status` on an already-claimed item. e.g. `advance US-006 in-review` |
| `gmwi` | `Get-MyWorkItem.ps1` | `<role> [statuses]` | Prints the active item(s) owned by that role. |
| `abandon` | `Abandon-WorkItem.ps1` | `<id> [-Force]` | Removes worktree, clears `owner`, reverts `status`. |
| `headings` | `Get-Headings.ps1` | `<id>` | Flat heading list. Run before any heading-targeted `vault_patch`/`vault_read`. |
| `setbody` | `Set-WorkItemBody.ps1` | `-WorkItem <id> -Body <string> -FrontmatterOverrides <hashtable>` | Combined body-plus-frontmatter write for an existing item: GETs the current frontmatter, merges only the named overrides on top (every other key survives byte-for-byte), and PUTs body + merged frontmatter together. Use whenever a stage advance also writes new body content in the same step. |
| `checkfm` | `Test-WorkItemFrontmatter.ps1` | `[id]` | Read-only frontmatter-completeness check. No id: whole-vault sweep, one line per offending item+field. With id: single-item check. Exit code 0 = clean, non-zero = N items flagged. Detection only, never a write-blocking gate. |
| `sync-worktrees` | `Sync-AllWorktreeState.ps1` | `[worktree-root]` | Scans every directory under `agents/worktrees/<task-id>` (the single sanctioned worktree scheme — see `Claim-WorkItem.ps1`'s `New-DevWorktree`; legacy `ArchitectureDSL-wiNNN-tN` dirs are not recognized), resolving each to a `WI-NNN` work item and writing its branch/last-edit/changeset into that item's `## Worktree State` heading (idempotent no-op if unchanged). No arg: defaults to `agents/worktrees/` under the repo root. Prints one line per worktree (`ok`/`skip`/`error`); exits non-zero if any worktree errored. Manual/on-demand — not wired into `claim`/`advance`. |

Role: full name or single-char code from `scripts/obsidian/RoleAliases.ps1`.

Every persona must source the token before its first `scripts/obsidian/` call. A missing `OBSIDIAN_TOKEN` means "source it," never a blocker to escalate or a reason to fall back to raw MCP calls.

Token setup + script call: one invocation, not two (fresh shell per Bash call otherwise loses `$env:OBSIDIAN_TOKEN`):

```
powershell -Command ". scripts/obsidian/Set-ObsidianToken.ps1; & scripts/obsidian/claim.ps1 q"
```

MCP directly only for: targeted heading/section reads, full-file `vault_write` for a genuinely new work item (no existing frontmatter fence to merge against). Use `setbody`/`Set-WorkItemBody.ps1` instead of a hand-composed `vault_write` for any existing item that needs body content and frontmatter written together — it merges rather than reconstructs, so it cannot silently drop a sibling key the caller's own reconstruction omitted.

Heading targets: prefix with document title — `["US-021 — <full title>", "Flags"]`, not `["Flags"]` (404s). Title uses em-dash (`—`), not hyphen. Copy title/heading key from same-turn `vault_get_document_map`/`headings`, never retype.

### Reading a work item

1. `vault_get_document_map` first, always — `version` (change hash), `frontmatterFields`, `headings` tree, `blocks`.
2. `vault_read` targeted by heading for just what's needed — dev: `Technical Direction` + `Tasks`; qa: `Use Cases` + `Acceptance Criteria` + `Technical Direction`; status/claim check: `targetType: "frontmatter"` only.
3. Full `vault_read` only for genuine whole-item review.
4. Don't re-fetch what's already in this turn's context.

Baseline headings: `Description`, `Use Cases`, `Acceptance Criteria`. Later: `Technical Direction`, `Test Plan`, `Tasks`, `Flags` — check `headings`, don't assume.

### Frontmatter contract

| Field | Type | Notes |
|---|---|---|
| `id` | string | `{Project}-{Type}-{N}`, e.g. `ADSL-US-024` |
| `title` | string | |
| `status` | string | `pipeline.md` stage-order table, includes `obsolete` |
| `owner` | string | role name |
| `blocked` | `yes`/`no` | |
| `feature` | `"[[FEAT-NNN]]"` | wikilink, omit if none |
| `depends-on` | list of `"[[id]]"` | wikilinks, omit if empty |
| `tags` | list | `work-item` / `feature`, + `blocked` if applicable |
| `repo` | string | Short repo slug identifying which repo this item targets, e.g. `CodeAnalyzer` or `ArchitectureDSL`. **Required for new work items.** Prevents architecting/planning against the wrong repo's code, scripts, or commit history — check this before any repo-specific verification. Existing items without it: leave unset if not confidently determinable from the item's own content rather than guessing. |
| `feedback` | freeform string | Written by the reviewer-type stage that sets `needs-revision` (code-reviewer, security-reviewer, qa). Cleared by the same-stage agent that reads it and advances the item forward past `needs-revision` — cleared on successful forward advance, left in place if the item goes back to `needs-revision` again (the next reviewer pass overwrites it with current feedback, so stale feedback never lingers across cycles). |
| `loop-count` | integer, absent/omitted = 0 | Incremented by the reviewer-type stage each time it re-sets `needs-revision` on an item that already has a loop-count (first bounce: field created at 1, not incremented from a phantom 0). Reset to absent/0 once the item advances past `needs-revision` to the next forward status — tracks consecutive same-cycle revisions only, not lifetime revision count, so WI-033's threshold check reads a clean per-attempt counter. Full audit trail (if ever needed) lives in Obsidian's own file version history, not a duplicate schema field. |
| `question` | freeform string | Written by any agent, any stage, when it hits genuine human-judgment ambiguity (per UC5). Cleared by the human answering it — cleared once the item's status moves off `needs-input`, not retained on the item itself. An audit trail of past questions is out of scope here, same as the dispatch mechanism's own scoping. |

### Writing a work item

Default: `vault_patch`, targeted at the specific heading (`targetType: "heading"`) or frontmatter field (`targetType: "frontmatter"`) being changed. Check `version` from this turn's `vault_get_document_map` before patching (optimistic concurrency — same hash already used for staleness checks elsewhere); if it's changed since your last read, re-read that one heading, not the whole file, then retry the patch.

When a stage advance also writes new body content (technical-direction, a test plan, a diff summary) in the same step, use `setbody`/`Set-WorkItemBody.ps1` — pass the full body and only the frontmatter keys actually changing (e.g. `status`). It reads the item's current frontmatter first and merges the overrides on top, so every untouched key (`blocked`, `feature`, etc.) survives byte-for-byte; this is the primary mechanism for a combined body-plus-frontmatter write, not a hand-composed `vault_write`.

Full-file `vault_write` is the fallback only: a genuinely new work item (no existing frontmatter fence to merge against), or the rare rewrite touching most headings at once. Never use it for a single-section edit; that's a `vault_patch` by definition, and never use it as a substitute for `setbody` on an existing item — hand-reconstructing the whole frontmatter block is exactly the failure mode `setbody` exists to prevent (WI-035).

Update `status` in the same turn as any stage content — never leave it stale. If both changed and no new body content is involved, that's two targeted `vault_patch` calls (or one `advance.ps1`), not one `vault_write`.

### Flags

`## Flags` heading, one bullet each:

```
- **F-N** (status, raised-by: role, category: category, task: <task-id>): summary
```

Category vocabulary + routing: `pipeline.md`.

Stage order, status ownership, claim protocol, output discipline, communication style: `pipeline.md`.
