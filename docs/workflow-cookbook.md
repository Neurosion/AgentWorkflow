# Workflow cookbook

One small, complete workflow per feature, in [`samples/features/`](../samples/features/). Each loads and is tested (`FeatureSampleTests` loads all of them; `FeatureSampleFlowTests` runs several through the real server). A test fails if the schema gains a key no sample shows.

For a full process, read the big samples (`samples/kanban.*.workflow.yaml`). For one feature, start here. Reference: [user guide](user-guide.md#workflow-yaml).

## Pick a recipe

| I want to... | Sample | Keys |
|---|---|---|
| Start from the smallest valid workflow | [01-minimal](../samples/features/01-minimal.workflow.yaml) | `id`, `flag-type`, `roles`, `types`, `initial`, `states`, `kind`, `children` |
| Limit moves to roles, or give a role its own variant | [02-roles](../samples/features/02-roles.workflow.yaml) | `role-sets`, `everyone`, `all`, `as` |
| Stop repeating the same action | [03-templates](../samples/features/03-templates.workflow.yaml) | top-level `actions`, `uses` |
| Demand content before a move, route on output, write sections | [04-guards-and-output](../samples/features/04-guards-and-output.workflow.yaml) | `guards`, `output`, `when`, `context` |
| Make a parent wait for children, or advance when they finish | [05-children-and-rollups](../samples/features/05-children-and-rollups.workflow.yaml) | `rollups.gates`, `rollups.advances`, `satisfies-*`, `derived`, `cascade` |
| Change or annotate other items on a move | [06-effects](../samples/features/06-effects.workflow.yaml) | `effects`, `set`, `record`, `related` |
| Review work, file findings, require a reply to each | [07-review-and-findings](../samples/features/07-review-and-findings.workflow.yaml) | `feedback`, `finding-type`, `resolves`, `cite: each`, `file-scope` |
| Time-box work and free abandoned items | [08-leases](../samples/features/08-leases.workflow.yaml) | `lease`, `keep-lease`, `when: {lease: expired}` |
| Let an agent ask a human and resume | [09-ask-and-answer](../samples/features/09-ask-and-answer.workflow.yaml) | `ask`, `answer`, `resume`, `to: origin` |
| Run lint, tests, merge or push around a move | [10-commands](../samples/features/10-commands.workflow.yaml) | `before`, `after`, `command`, `with` |
| Land work as a pull request | [11-pull-request](../samples/features/11-pull-request.workflow.yaml) | `before` (push, open PR), `output.schema` guarding a command input |
| Stop an endless review loop and hand it to a human | [12-bounce-cap](../samples/features/12-bounce-cap.workflow.yaml) | `max-entries`, `min-entries` |
| Track extra data on every item (estimate, team, urgent) | [13-custom-fields](../samples/features/13-custom-fields.workflow.yaml) | `fields`, `set` on a declared field, field filter in `query_work_items` |
| Pin work to a role until it hands off, or keep the pin across a question | [15-assignment](../samples/features/15-assignment.workflow.yaml) | `keep-assignee` (default: assignment clears at the next transition) |

Every sample header names the keys it shows and carries comments on the why.

## Try a sample

1. Point a server at it: `Workflows__<id>` = path to the sample (see [user guide: setup](user-guide.md#setup)). `10-commands` also needs `Commands__Path=samples/commands.yaml` and `Worktree__RepoRoot`.
2. `get_workflow_diagram` (mermaid) shows states and moves. `get_workflow(full=true)` (json) shows everything resolved; without `full` it is an outline.
3. Add a typed note (frontmatter `type`, `status` = a state of that type), then `claim_next` and `submit`.

## For an AI assistant helping a user build a workflow

Loop:

1. Ask what the states are, who moves items between them (roles), and what each move must produce or require. One sentence per move.
2. Copy the closest sample from the table. Do not start from the big samples unless asked.
3. Edit. Keep one `claim` per state-role pair; every non-terminal state needs a way out; every terminal state has `kind: terminal`.
4. Load it. A server restart or `get_workflow(full=true)` prints every failure with its YAML path. Fix all of them, then reload.
5. Prove it: submit the happy path and one refused path against a scratch vault before telling the user it works.

Rules that load errors teach (each was hit while writing the samples):

- A `states` selector in an effect needs exactly one child type. Add `types: [<type>]` on `siblings`/`children` targets.
- `output.schema` paths are relative to the workflow file and must stay inside its folder.
- A gate checks children that exist before the submit. A submit that files children cannot satisfy a gate on its own move: file children in one move, gate the next.
- `submit` needs an `output` object even when empty (`{}`); a missing one surfaces as `internal-error`.
- A claim that moves the item to another state needs an expiry action in the target state.
- A `status` effect needs a `roles: system` action out of every selected state.
- Never invent keys: unknown keys fail load. The schema is the source of truth (`src/AgentWorkflow.Infrastructure/Workflows/workflow.schema.json`).

## Keeping samples true

- Add a key to the schema, add a sample that shows it, or `Every_schema_key_is_shown_by_some_sample` fails.
- Change a sample, keep its recipe row and header in step.
- Behaviour a recipe promises should have a case in `FeatureSampleFlowTests`.
