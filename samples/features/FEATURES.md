# Feature ladder

Each feature has one sample that introduces it. A sample uses only features from earlier rungs and stays near 60 lines. Samples are listed in learning order; files are named by rung number.

## Basics

| Target | Sample | Introduces |
|---|---|---|
| 01 | 01-minimal | `id`, `types`, `initial`, `states`, state actions, `to`, derived terminal states, `satisfies-dependencies` |
| 02 | 02-roles | `roles`, `role-sets`, `claimers`, `system`, `definition-readers`, `operators`, `as` |
| 03 | 03-leases | `lease`, `lease-take`, `lease-release`, `lease-claimed-by`, `lease-free`, `on: lease-expired` |
| 04 | 04-assignment | `assign`, `unassign`, pin semantics |
| 05 | 05-custom-fields | `parts`, `set`, `if: fields-present` |
| 06 | 06-guards-and-output | `context`, `if` guards (`sections-present`, `fields-present`, `no-unresolved`), `output` (a schema whose properties write parts), `when` |
| 07 | 07-retitle-and-loop | `title` schema property, self-loop, action with no `to` |

## Structure

| Target | Sample | Introduces |
|---|---|---|
| 08 | 08-templates | root `actions`, `uses`, same-name inheritance, merge rule |
| 09 | 09-shared | `shared` (`for` and `in` forms), selectors |
| 10 | 10-children-and-rollups | `children` guard, `on: child-settled`, `output.children`, `satisfies-siblings`, parent-in guard |
| 11 | 11-links | `links`, `deps-satisfied`, symmetric kinds |
| 12 | 12-create | `create`, `root`, `create_item`, view `creates` |

## Flow

| Target | Sample | Introduces |
|---|---|---|
| 13 | 13-ask-and-answer | `ask`, `answer`, `to: return`, `return-to` |
| 14 | 14-bounce-cap | `iterations`, `reset-on`, escalate |
| 15 | 15-effects | `effects`, `target`, `fire`, `record`, cascade (`cascade.max-steps`) |
| 16 | 16-side-actions | no `to`, `roles: everyone`, `output.link-targets` |

## Integration

| Target | Sample | Introduces |
|---|---|---|
| 17 | 17-review-and-findings | `criteria`, `output.review` (covers, of, findings), `output.resolves`, file scope (`file-scope: <part>`) |
| 18 | 18-commands | `before`, `after`, `command`, `with`, `{placeholders}` |
| 19 | 19-path-sets | `path-sets`, `scope-within`, `scope-outside`, `scope-offenders`, `as` |
| 20 | 20-pull-request | commands with a hosted service, token env, output pattern checks |

## Capstone and derived

| Target | Sample | Introduces |
|---|---|---|
| 21 | 21-capstone | review loop + children + commands combined, from earlier features only |
| 22 | 22-derived | `derived` views |

## Recipes

| I want | Sample |
|---|---|
| The smallest valid workflow | 01-minimal |
| A claim that expires | 03-leases |
| A review that may bounce, then goes to a human | 14-bounce-cap |
| Written findings fixed before approval | 17-review-and-findings |
| A story with tasks that finish it | 10-children-and-rollups |
| An agent asks a human and waits | 13-ask-and-answer |
| Run tests or a build on a move | 18-commands |
| Land through a pull request | 20-pull-request |

## Prebuilt workflows

| Sample | Use |
|---|---|
| `../getting-started.workflow.yaml` | dev and reviewer work, `human` reads the board; the [getting started](../../docs/getting-started.md) walk-through |
| `../default.workflow.yaml` | realistic default: stories, tasks, review, ask, issues |
| `../pr-flow.workflow.yaml` | dev-review landing through a pull request (needs `Commands:Path`) |
| `../agentworkflow.workflow.yaml` | this repo's own workflow |
| `../commands.yaml` | command catalog for the samples that run commands |
