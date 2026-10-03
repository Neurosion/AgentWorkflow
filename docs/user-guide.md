# User guide

For the human operator: concepts, setup, editing the workflow, daily ops, troubleshooting. Agent-side loop: [agent-instructions.md](agent-instructions.md). Internals: [dev-guide.md](dev-guide.md).

## Concepts

| Concept | Meaning |
|---|---|
| Item type | `types.<name>` in the YAML. Own state machine, stages, derived rules. Code names no type; everything is data. |
| State | Bare name = `normal`. `kind: terminal` or `kind: park`. Flags `satisfies-dependencies`, `satisfies-siblings`. |
| State class | Selector over a type's states: `terminal`, `non-terminal`, `park`, `satisfies-dependencies`, `satisfies-siblings`. Resolved per type, so one rule spans types. |
| Transition | `from` (one or list) → `to` (or `return-to-origin: true`), `trigger`, `roles`, optional `when` (one output field = value), `guards`, `effects`, `run` (configured commands). |
| Role | Any name a stage or transition uses. Reserved: `system` (rollup advances and effect-driven moves); never a session. |
| Stage | `(state, role)`: items in that state are claimable by that role. Declares lease, projection, output schema, output map, review. |
| Lease | Claim = lease `{owner: actor, expires}`. Stage `lease` (ISO 8601, e.g. `PT2H`) or `Workflow:DefaultLeaseDuration` (1h). Expired lease = claimable by anyone. |
| Claim | `claim_next`: next ready item for the role. Order: own held lease (renew) → assigned to role → stage order in YAML → priority (child uses parent's; unset last) → natural id. |
| Readiness | Right state + stage role; not assigned to another role; no foreign live lease; parent in `parent-states` (if set); every `depends-on` met (sibling edge: `satisfies-siblings`; else `satisfies-dependencies`), incl. ancestors' deps; no blocking reconcile finding. |
| Submit | From a stage state: caller must hold the lease (own expired lease still counts until someone else claims). Output validated (schema, guards, `when`, allowed keys) → item moves, lease released, children/sections/relations written, effects applied, parents advanced. Any failure = every reason returned, nothing written. |
| Gate | `rollups.gates`: parent may enter `to` only if its direct children of `child` types are `all-in`/`any-in`/`none-in` a selector; `min` blocks the vacuous pass over zero children. |
| Advance | `rollups.advances`: when ≥ 1 child of `child` type exists and all are in `states`, fire `trigger` on the parent as role `system`. Runs after every commit, cascading up. |
| Derived state | `derived`: named condition (item in `state`, if set, and every `when` holds); same name = OR. Conditions: latest activity outcome, child quantifier, `lease: held\|free`. Read via `get_derived_state` → `{state, status, derived[]}`; `status` = first rule that holds in YAML order (the one display label; null = show `state`). Stored state stays the lifecycle; informational, never moves anything. |
| Effect | Transition `effects`: set `status`/`assignee`/`priority` on `self`, `children`, `siblings` or `parent`, filtered by `types`/`states`. Values: literal or JsonLogic. Target's lease is released. |
| Review | Stage `review: {feedback: child-items \| activity-records}`. Output `{outcome: clean\|findings, findings: [...]}`; findings become finding-type child items or activity records on the item. Records an activity (`review-pass` default). |
| Finding | `finding-type` child from a `child-items` review. Must reach terminal before parent gates pass (sample). |
| Flag | `flag-type` child, raised by any non-human role on any item, any state, no lease. No stage: not claimable. Humans resolve it via `submit`. |
| Decision | `ask_decision` parks the held item in its type's `park` state with a question; lease kept. `answer_decision` returns it to the state it was asked from. |
| Assignment | `assign` (human roles) sets `assignee` to a role owning one of the type's stages; that role claims it first, other roles skip it. |
| File scope | Types with `file-scope: true` carry globs (`scope`) set by the stage that created them. The PreToolUse hook blocks edits outside the actor's one live file-scoped lease. |
| Reconcile | Read-time integrity report per item: `blocking` (item can't be claimed/submitted) and `warnings` (e.g. `unfired-rollup`, `legacy-format`). |

```mermaid
sequenceDiagram
    participant Agent
    participant Server as MCP server
    participant Store as Obsidian note

    Agent->>Server: claim_next(role)
    Server->>Store: read candidates, check readiness
    Store-->>Server: item + version token
    Server-->>Agent: item id + lease

    Agent->>Server: submit(item, output)
    Server->>Store: re-read item (token check)
    Server->>Server: validate output, guards, gates
    alt checks fail
        Server-->>Agent: violations, nothing written
    else checks pass
        Server->>Store: write children/effects, then item last
        Server->>Store: cascade rollups to parents
        Server-->>Agent: new state
    end
```

## Roles and tools

Derived from the definition per role (`RoleTools`); a tool a role can't use is neither listed nor callable (`role-denied`).

| Tool | Who gets it |
|---|---|
| `get_work_item`, `query_work_items`, `get_context`, `get_derived_state`, `list_permitted_actions`, `workflow_state`, `workflow_summary`, `get_workflow`, `get_workflow_diagram`, `list_ready_work` | every role |
| `claim_next` | roles owning ≥ 1 stage |
| `submit` | roles on any transition other than `ask`/`answer` |
| `raise_flag`, `ask_decision` | roles not on any `answer` transition (agents) |
| `answer_decision`, `assign` | roles on an `answer` transition (humans) |
| `check_file_scope` | roles owning a stage of a `file-scope` type |

Sample (verified by starting the server): `dev` and `code-reviewer` get read tools + `claim_next`, `submit`, `raise_flag`, `ask_decision`, `check_file_scope`; `human` gets read tools + `submit`, `answer_decision`, `assign`.

## Setup

### 1. Obsidian

- Install the **Local REST API** community plugin; note the API key and port (default `https://127.0.0.1:27124/`).
- Pick a notes folder (e.g. `Work Items`); item note = `<folder>/<id>.md`.
- Pin the plugin's self-signed cert (recommended):

  ```sh
  openssl s_client -connect 127.0.0.1:27124 </dev/null 2>/dev/null \
    | openssl x509 -noout -fingerprint -sha256 | cut -d= -f2 | tr -d :
  ```

- Server writes temp notes under `_agentworkflow/tmp` (`Obsidian:TempFolder`); leave it alone.

### 2. Server

Pack into a local NuGet folder feed; each consuming repo then resolves an immutable, versioned copy via `dnx` — no shared build directory, no lock contention between repos running the server concurrently.

```powershell
scripts/pack-local.ps1            # feed: $env:AW_LOCAL_FEED, else ~/.nuget-local
```

Every run stamps a new `0.1.0-local.<timestamp>` version and builds in a private folder, so a running server never blocks the next pack. Launch the newest with `dnx AgentWorkflow.Mcp --prerelease --add-source <feed> --yes`; reconnect the MCP server in Claude Code to pick up a new pack.

Running `dotnet <repo>/src/AgentWorkflow.Mcp/bin/Release/net10.0/AgentWorkflow.Mcp.dll` directly works for a quick check, but the running server locks that folder and blocks rebuilds; prefer the packed tool (identity comes from a per-call token, see below).

Settings sources, later wins: `appsettings.json` next to the binary (never the working directory: a planted file there could redirect the store and leak the key), env vars (`__` = `:`), command line.

| Key | Env var | Notes |
|---|---|---|
| `Workflows:<id>:Path` | `Workflows__<id>__Path` | Definition YAML for workflow id `<id>` (a token names which id it's for). Relative to working dir; use absolute. At least one id required. |
| `Workflow:DefaultLeaseDuration` | `Workflow__DefaultLeaseDuration` | Default `01:00:00`. Process-global, shared by every workflow id. |
| `Session:TokenSecret` | `Session__TokenSecret` | HMAC secret the server verifies every call's token against. Same secret `mint-token` (below) signs with. Keep in env, not files. |
| `Obsidian:BaseAddress` | `Obsidian__BaseAddress` | Default `https://127.0.0.1:27124/`. Trailing `/`. https (http loopback only). |
| `Obsidian:ApiKey` | `Obsidian__ApiKey` | Keep in env, not files. |
| `Obsidian:CertificateThumbprint` | `Obsidian__CertificateThumbprint` | SHA-256 hex. Unset = normal chain validation. |
| `Obsidian:NotesFolder` | `Obsidian__NotesFolder` | Vault-relative; empty = root. |
| `Obsidian:Timeout` | `Obsidian__Timeout` | Per request, default 10s. |
| `Hierarchy:MaxDepth` | `Hierarchy__MaxDepth` | Ancestor walk limit, default 8. |
| `Reporting:MaxItems` | `Reporting__MaxItems` | Store-wide `workflow_summary` scan cap, default 1000. |
| `ObsidianReading:QueryableSections` | `ObsidianReading__QueryableSections__0` | Sections `query_work_items` may regex; default none. |
| `ObsidianReading:RelationKinds` | `ObsidianReading__RelationKinds__0` | Custom relation kinds the workflow declares; default none. No longer auto-derived from the definition (identity, and so which definition, resolves per call now — declare them explicitly). |
| `LegacyReading:TypeByIdPattern` | `LegacyReading__TypeByIdPattern__0__Pattern`, `…__0__Type` | Legacy notes (no `type`): id regex → type. |
| `Worktree:RepoRoot` | `Worktree__RepoRoot` | Absolute repo path; required for `open_worktree` (server starts without it). Also `Worktree:BranchPattern` (default `task/{id}`), `Worktree:PathPattern` (default `agents/worktrees/{id}`, repo-relative). |
| `Commands:Path` | `Commands__Path` | YAML command catalog: the allowlist of commands a workflow `run` may name. Unset = no commands. Invalid file fails startup with YAML paths. Format: `samples/commands.yaml` header. |
| `Hook:Timeout` | `Hook__Timeout` | Hook verb budget, default 10s. |

Startup fails (exit 1, message on stderr, nothing served) on invalid options or an empty/malformed `Workflows:` registry. A bad/missing/unknown-id token, or a workflow id whose file is missing or fails to load, no longer fails startup — it fails just that call (`internal-error`, nothing else served either).

### Minting identity tokens

Identity is no longer a process-startup concern: one server process serves whichever persona's token accompanies each call. Mint one token per persona:

```sh
dotnet dnx AgentWorkflow.Mcp@0.1.0-beta --yes -- mint-token --workflow default --role dev --actor dev-1
```

Prints an HMAC-signed token (same secret as `Session:TokenSecret`) to stdout. The token carries `workflowId`/`role`/`actor` as claims; the server verifies it server-side, so it's unforgeable — but it rides as a normal, visible tool-call argument (`token`), not a hidden channel, since no MCP client (including Claude Code's) lets an agent attach custom per-call metadata. **The agent must be told, in its own instructions, to pass its token as the `token` argument on every call** (see [agent-instructions.md](agent-instructions.md)); nothing forwards it automatically, and nothing server-side stops an agent from using the wrong persona's token if its instructions don't tell it not to (the persona-file-read guard that would close that gap isn't built yet).

Every listed tool declares `token` as a required string, so a client building a call from the schema includes it.

To mint for several roles at once, `mint-token --workflow <id> --roles dev,qa --actor run1` prints a JSON object `role -> token`; each token's actor is `<actor>-<role>`. Minting is never an MCP tool (an agent that could call it could mint any role): it is the CLI, the user-only `/act-as <role> <action> <item>` skill, and the `mint-role-tokens` skill for an orchestrator that gives each subagent only its own token. Whoever runs the CLI needs `Session:TokenSecret`, so keep it out of subagent environments.

`ListTools` is the one exception: the MCP protocol's `ListToolsRequestParams` carries no per-call argument at all (only a pagination cursor), so no token can ride on it either — a server with no default identity lists no tools until a `CallTool` with a valid token succeeds.

### 3. Claude Code

`samples/claude-code/` has `mcp.json` (one server entry, no role/actor args), `settings.json` (vault Write/Edit deny + `obsidian` MCP deny + PreToolUse hook) and a README with install steps and live checks. Entry shape:

```json
{
  "mcpServers": {
    "workflow": {
      "type": "stdio",
      "command": "dotnet",
      "args": ["dnx", "AgentWorkflow.Mcp@0.1.0-beta", "--yes"],
      "env": {
        "Obsidian__BaseAddress": "https://127.0.0.1:27124/",
        "Obsidian__ApiKey": "${OBSIDIAN_TOKEN}",
        "Obsidian__CertificateThumbprint": "<sha256-hex>",
        "Obsidian__NotesFolder": "Work Items",
        "Workflows__default__Path": "/abs/AgentWorkflow/samples/kanban.basic.workflow.yaml",
        "Session__TokenSecret": "${SESSION_TOKEN_SECRET}"
      }
    }
  }
}
```

- One process now serves every persona in the session; mint a token per persona (above) and give each agent its own.
- File-scope hook (dev sessions): `... dnx AgentWorkflow.Mcp@0.1.0-beta --yes -- hook pre-tool-use --role dev --actor dev-1` on `Write|Edit|MultiEdit`, same env as the server. This path still identifies itself by CLI args, not a token (it's a per-process check, not a per-call one). Exit 2 blocks. Keep the Claude Code hook `timeout` above `Hook:Timeout`.
- Paste [agent-instructions.md](agent-instructions.md)'s short block (including the `token` argument instruction) into each agent's CLAUDE.md.
- Run the F-9 live checks (`samples/claude-code/README.md`) on a scratch vault first.

## The workflow YAML

Validated at load by the embedded `workflow.schema.json` plus domain invariants (reachability, gate/advance sanity, effect targets). Errors carry the YAML path. YAML aliases are rejected.

### Sample walkthrough (`samples/kanban.basic.workflow.yaml`)

```yaml
id: kanban
flag-type: flag            # type raise_flag creates
finding-type: finding      # default child type for child-items reviews
cascade: {max-steps: 50}   # optional: most state changes one submit may cause (default 50)

types:
  story:
    initial: backlog
    states:
      - backlog            # bare = normal
      - {name: done, kind: terminal, satisfies-dependencies: true}
      - {name: obsolete, kind: terminal}                  # abandon: never inferred, fire by name
      - {name: awaiting-human, kind: park}                # ask_decision target
    transitions:
      - {from: backlog, to: defined, trigger: defined, roles: business-analyst}
      - {from: defined, to: architected, trigger: architected, roles: architect,
         guards: [{name: sections-present, args: Description}]}
      - {from: in-progress, to: in-review, trigger: tasks-complete, roles: system}  # fired by advance
      - {from: awaiting-human, return-to-origin: true, trigger: answer, roles: human}
    stages:
      - state: backlog
        role: business-analyst
        output-schema: schemas/story-backlog.json      # relative to the YAML
        output:
          sections: {description: Description, ...}   # output key → note section
      - state: defined
        role: architect
        projection: [Description, Use Cases, Acceptance Criteria]  # sections get_context returns
        output:
          sections: {technical-direction: Technical Direction}
          relations: [depends-on, blocks]              # output.relations kinds allowed
          children: [task, code-review, security-review]  # output.children types allowed
    derived:
      - {name: needs-revision, when: [{child: code-review, any-in: changes-requested}]}

  task:
    id-suffix: T           # child id = <parent>-T<n>
    file-scope: true
    stages:
      - {state: backlog, role: dev, parent-states: in-progress,   # claimable only while story in-progress
         parent-projection: [Technical Direction, Test Plan],
         output: {resolves: review-pass}}                          # resolves open review activities
      - {state: in-review, role: code-reviewer,
         review: {feedback: activity-records}}                     # findings as records on the task
    transitions:
      - {from: in-review, to: done, trigger: approved, roles: code-reviewer, when: {outcome: clean}}
      - {from: in-review, to: backlog, trigger: changes-requested, roles: code-reviewer, when: {outcome: findings}}

children:                  # allowed parent → child types; "*" = any parent
  - {parent: story, child: [task, finding, code-review, security-review]}
  - {parent: "*", child: flag}

rollups:
  gates:
    - {parent: story, to: done, child: task, all-in: {class: satisfies-dependencies}}
    - {parent: story, to: test-planned, child: task, all-in: backlog, min: 1}
  advances:
    - {child: task, states: {class: satisfies-dependencies}, parent: story, trigger: tasks-complete}
```

Sample flow: BA defines story → architect adds Technical Direction + tasks + one code-review and one security-review child → QA adds Test Plan → dev starts story, then claims tasks → code-reviewer approves tasks → advance moves story to `in-review` → review children pass → `human` approves story to `done`.

```mermaid
---
config:
  layout: elk
  theme: forest
---
stateDiagram-v2
    direction TB
    [*] --> backlog
    backlog --> defined: business-analyst / defined
    defined --> architected: architect / architected
    architected --> test_planned: qa / test-planned
    test_planned --> in_progress: dev / started
    in_progress --> in_review: rollup / tasks-complete
    in_review --> done: human / approved
    backlog --> obsolete: any role / obsoleted
    defined --> obsolete
    architected --> obsolete
    test_planned --> obsolete
    in_progress --> obsolete
    in_review --> obsolete
    backlog --> cancelled: human / cancelled
    defined --> cancelled
    architected --> cancelled
    test_planned --> cancelled
    in_progress --> cancelled
    in_review --> cancelled
    done --> [*]
    obsolete --> [*]
    cancelled --> [*]
```

`get_workflow_diagram()` renders this straight from the loaded YAML — use it after editing the definition instead of hand-updating a diagram.

### Output map

Submit `output` top-level keys allowed for a stage (`workflow_state` shows them as `requires.keys`):

- `output.sections` keys: string → replaces that note section.
- `activities`: `[{kind, outcome, note?}]`, `kind` in `output.activities`.
- `relations`: `{<kind>: [ids]}`, kind in `output.relations`.
- `children`: `{<type>: [{id?, title, scope?, depends-on?, sections?}]}`, type in `output.children`. `id` of an existing child this stage created (still in initial state) updates it; otherwise new (needs `title`). `scope` only for `file-scope` types.
- Review stages: `outcome` (`clean`|`findings`) and `findings` (child-items: `[{title, depends-on?, sections?}]`; activity-records: `[{title, text}]`). `findings` outcome needs ≥ 1 finding; `clean` needs none.
- Fields read by leaving transitions' `when` or `fields-present` guards.
- `output-schema` (JSON Schema 2020-12) validates the whole object. Blank strings are always rejected.

### Guards

| Name | Args | Checks |
|---|---|---|
| `sections-present` | section names | Item has non-empty sections (judged before output). |
| `fields-present` | output field names | Output carries the fields. |
| `no-unresolved` | activity kinds (none = any kind) | Item has no open activity of those kinds; one violation per open record, targeting its ref or kind. Evaluated on submit; not yet in claim readiness. |
| `output-schema` | one schema path | Output validates against it. A stage's `output-schema` is added automatically to its role's non-abandon transitions out of that state. |

### How to

- **Add a type**: `types.<name>` with `initial`, `states`, `transitions`; `id-suffix` if it is ever a created child; add `children` rules for its parents; add a stage to make it claimable.
- **Add a stage**: `stages: [{state, role, ...}]` on a non-terminal state. New role name = new session role. Optional `lease`, `projection`, `parent-projection`, `parent-states`, `output-schema`, `output`, `review`.
- **Add a gate**: `rollups.gates: [{parent, to, child, all-in|any-in|none-in, min?}]`. Blocks the parent's transition into `to`; shows up as a `blockers` entry in `workflow_state`.
- **Add an effect** (JsonLogic): on a transition:

  ```yaml
  - {from: changes-requested, to: pending, trigger: findings-resolved, roles: system,
     effects: [{target: siblings, types: [code-review, security-review],
                states: {class: satisfies-dependencies}, set: {status: pending}}]}
  # each target type needs a matching effect transition:
  - {from: passed, to: pending, trigger: rereview, roles: system}
  ```

  - `set` fields: `status`, `assignee`, `priority`. `self` can't set `status`.
  - Value: scalar = literal; object = JsonLogic. Operators: `var`, `if`, `==`, `!=`, `===`, `!==`, `<`, `<=`, `>`, `>=`, `and`, `or` (narrow with `Workflow:ExpressionOperators`).
  - `var` roots: `item`, `target`, `parent`, `children`, `siblings` (each `{id, type, status, assignee, priority, parent}`), `output`. E.g. `{priority: {if: [{"==": [{var: output.outcome}, findings]}, 1, {var: target.priority}]}}`.
  - Literal `status` needs a `roles: system` transition from every selected state; targets' gates apply; target leases are released.
  - `system` transitions may declare `effects` of their own (an item an effect moves fires them). A `system` transition with `when` is never an effect route (effects have no output); `ask`/`answer` may not have effects.
  - A submit plans its whole cascade (effects, effects of moved items, parent advances) before writing. Each item may change state once per submit (`cascade-cycle`), and the total is capped by `cascade.max-steps` (`cascade-limit`; the message lists the steps). Either refuses the submit and writes nothing; `record`/`related` writes are not counted, only state changes. `submit(..., dry_run: true)` returns the planned steps and writes nothing.
  - Writes are still one note at a time, not atomic: if a write fails after the item commits, the rest of the advances stop and `unfired` says why.

- **Leave a record on related items**: an effect may `record` an activity instead of (or with) `set`. Target `related` follows one relation of the firing item (`relation:` required, and only valid with `related`). The record's `ref` is the firing item's id; a re-fire adds nothing while an open record of that kind and ref stands. Written in the same operation as the transition.

  ```yaml
  - {from: backlog, to: in-review, trigger: submitted, roles: dev,
     effects: [{target: related, relation: blocks,
                record: {kind: dev-note, outcome: upstream-submitted, note: optional}}]}
  ```

- **Require a submit to name each record it resolves**: stage `output.resolves` entries are a kind, `{kind, cite: each}`, or a list of either. Bare kind = resolve every open record of it. `cite: each` = submit must carry `resolved: [<ref>...]` naming every open record of that kind, else refused.

  ```yaml
  output: {resolves: [review-pass, {kind: dev-note, cite: each}]}
  ```

- **Run a command on a transition**: `run: [{command: <name>, with: {<input>: <template>}}]`. Commands live in the catalog YAML (`Commands:Path`), not the workflow. Unknown command, missing required input or unknown input fails load.

  ```yaml
  - {from: backlog, to: in-review, trigger: submitted, roles: dev, run: [{command: run-tests}]}
  - {from: merging, to: done, trigger: landed, roles: dev, run: [{command: merge-branch, with: {ref: "{branch}"}}]}
  ```

  `run` happens before the commit; a failure rejects the submit. `after: [{command: ...}]` happens once the transition is committed: a failure is reported in `unfired`, never rolls back, and the command may not `records` an activity. `keep-lease: true` keeps the holder's lease through the transition (default: any non-claim transition releases it).

  Catalog:

  ```yaml
  commands:
    merge-branch:
      executable:
        name: git
        args: [-C, "{repo}", merge, --no-ff, {if: message, args: [-m, "{message}"]}, "{ref}"]
      inputs:
        ref: "(?!-)[A-Za-z0-9][A-Za-z0-9/_.-]*"                       # bare pattern = required
        message: {pattern: "(?!-)[A-Za-z0-9 ._:,()/-]{1,120}", required: false}
      env: [PATH, HOME, GIT_TERMINAL_PROMPT: "0"]
      records: merge
  ```

  - `executable`: name alone, or `{name, args}`. Never a shell.
  - `args`: ordered list. Conditional group: `{if: input, args: [...]}`, `{unless: input, ...}`, `{if: {input: x, equals: v}, ...}`.
  - `inputs`: bare pattern = required; `{pattern, required: false, default}` = optional. Value must match the pattern fully and not start with `-`. Optional input without default may only appear in a group guarded by `if` on it. A `with` template with no value counts as unset.
  - `env`: only variables the child gets. `NAME` = pass through; `NAME: value` = literal; `NAME: {from: SERVER_VAR}` = remap (must be set at startup).
  - `timeout` (`30s`/`2m`/`1h`, default `2m`), `max-output` (chars, tail kept, default 4000), `working-directory` (template), `records` (activity kind written on success).
  - Runs in list order after the transition is planned, before any write. Non-zero exit or timeout = `command-failed` + output tail; nothing written. Success with `records` adds a `clean` activity (note = output) in the same write.
  - Variables: `{item.id}` `{item.type}` `{item.state}` `{actor}` `{branch}` `{repo}` `{worktree}` (last two need `Worktree:RepoRoot`), `{output.<key>}` (string fields), plus inputs. Values are never re-expanded.
  - Retries re-run commands: make them idempotent.

Check after editing: restart a server (load errors print with YAML paths) and call `get_workflow` (json) or `get_workflow_diagram` (mermaid).

## Day-to-day

- **Where things stand**: `workflow_summary()` → per type/state counts, live/expired leases, transitions; `from`/`to` (ISO date/time, inclusive) filter transitions; `truncated: true` past `Reporting:MaxItems`.
- **One item**: `workflow_state(item_id)` → state, stage role, lease (holder, expiry, live), assignee, priority, `moves` (per trigger: `permitted`, `blockers` = what stops it now, `requires` = schema/fields/when/keys the submit needs), `claimBlockers`, children, history.
- **The workflow**: `get_workflow(type?)` (json) or `get_workflow_diagram(type?)` (one `stateDiagram-v2` per type, paste into an Obsidian ```` ```mermaid ```` block).
- **What's ready to claim**: `list_ready_work(role)` → every item ready for that role, in claim order, without leasing any of it.
- **Answer decisions**: find parked items (`query_work_items {"fields": {"status": "awaiting-human"}}`), read `pendingDecision` (question, options, askedBy, askedAt) from `get_work_item` or `workflow_state(item_id)`, `answer_decision(item, answer)`.
- **Resolve flags**: `query_work_items {"fields": {"type": "flag", "status": "open"}}` → `submit(item, {}, "resolved")` or `"superseded"`.
- **Approve / cancel**: `submit(story, {}, "approved")`; `cancelled` needs every child terminal (gate).
- **Leases**: submit from a stage state needs the caller's lease, unless every role on the transition is human (owns no stage). So `human` moves out of stage states (finding `open` → `wont-fix`, story → `cancelled`) need no lease.
- **Direct work**: `assign(item, role)`; blank assignee unassigns. State and lease unchanged.
- **Stale lease**: wait for expiry; the next `claim_next` takes it.

## Troubleshooting

Tool errors: `{"violations": [{"code", "message", "target"}]}`.

| Code | Cause | Fix |
|---|---|---|
| `store-unavailable` | Obsidian closed, plugin off, wrong URL/key, cert mismatch, timeout. | Check Obsidian + plugin; `curl -k -H "Authorization: Bearer $OBSIDIAN_TOKEN" https://127.0.0.1:27124/`; check thumbprint. Details in server stderr. |
| `precondition-failed` | Note changed between read and write (token mismatch). Nothing written by that step. | Re-read and retry. |
| `not-ready` / `dependency-unmet` / `lease-held` | Claim/submit readiness unmet. | `workflow_state(item)` → `claimBlockers`/`blockers`. |
| `no-ready-task` | Nothing claimable; each candidate's reasons follow. | Read the listed reasons. |
| `ambiguous-transition` | Several triggers apply to the output. | Pass `trigger` (see `list_permitted_actions`). |
| `illegal-transition` / `role-denied` / `guard-failed` / `schema-invalid` / `rollup-blocked` | Move not allowed, wrong role, guard, output invalid, gate unmet. | `workflow_state(item)` → `moves[].requires`/`blockers`. |
| `legacy-format` | Note has no `type` frontmatter (legacy layout). Read-only until migration (T16). | Don't write it via the server. |
| `unfired-rollup` (warning) | An advance's condition holds but its trigger didn't fire (crash, race, a failed write). | Inspect with `workflow_state(parent)`; submit `unfired` lists skipped steps. |
| `uncommitted-child` (blocking) / `uncommitted-effect` (warning) | Submit wrote children/effect targets, then the item's commit failed. Orphan child can't be claimed. | Retry the submit (new ids); clean up orphans by hand. |
| `internal-error` | Unexpected exception. | Server stderr. |
| Hook blocks every edit | No live lease on a file-scoped item, or several (ambiguous), or path out of scope/outside repo. | `claim_next` first; one file-scoped item per actor; check `scope`. |
| Server exits 1 at start | Bad options, or an empty/malformed `Workflows:` registry. | Read stderr. |
| Call rejected, no violation, nothing listed | Missing/bad/wrong-persona `token` argument. | Check the agent's instructions actually include `token: "<minted token>"` on every call. |

## Safety

- Never edit item notes by hand while agents run; if you must, expect `precondition-failed` for in-flight writes. Agents must never edit them (sample `settings.json` denies it).
- The server never `PUT`s a note; writes are token-checked `PATCH`, creates are temp `POST` + `MOVE`.
- API key in env only; appsettings from the binary folder only.
- Multi-note writes are ordered, not atomic: a failure names what was already written and reconcile shows it on read.
- Legacy notes are never written.
