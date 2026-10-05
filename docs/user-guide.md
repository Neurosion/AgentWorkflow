# User guide

For the human operator: concepts, setup, editing the workflow, daily ops, troubleshooting. Agent-side loop: [agent-instructions.md](agent-instructions.md). Internals: [dev-guide.md](dev-guide.md).

## Concepts

| Concept | Meaning |
|---|---|
| Item type | `types.<name>` in the YAML: `initial`, `states`, `derived`. Code names no type; everything is data. |
| State | `types.<t>.states.<s>`. Keys: `actions`, `kind` (`normal` default, or `terminal`), `satisfies-dependencies`, `satisfies-siblings`, `context`, `output`. |
| State class | Selector over a type's states: `terminal`, `non-terminal`, `satisfies-dependencies`, `satisfies-siblings`. Resolved per type, so one rule spans types. |
| Action | `states.<s>.actions.<trigger>`: `roles`, `to`, optional `when` (one output field = value), `guards`, `effects`, `output`, `before`/`after` (configured commands), `keep-lease`, `keep-assignee`, `lease`, `context`. The key is the trigger a submit names. |
| Action template | Top-level `actions:`. A state action of the same name (or `uses: <template>`) inherits its keys; any key it sets replaces the template's value whole. A bare name (`obsoleted:`) is the template as is. |
| `all` | Pseudo-state `states.all.actions`: added to every non-terminal state of the type. Not a real state; do not redeclare an action it already gives. |
| Role | Any name in `roles:`. Built in: `system` (rollup advances, effect-driven moves; never a session). `role-sets` name groups; built in: `everyone` (every declared role), `claimers` (every role holding a claim). |
| Target | `to: <state>`, or `to: origin` = back to the state the item was in before it entered the current one. |
| Claim | An action with `lease` (`true` = default duration, or ISO 8601 like `PT2H`). No `to` = take the lease in place (self-loop). `claim_next` fires it. The claimer then submits the work by trigger name. |
| Lease | `{owner: actor, expires}`. Default `Workflow:DefaultLeaseDuration` (1h). Expired lease = claimable by anyone. |
| Lease expiry | A claim that moves the item to another state needs a `roles: system` action with `when: {lease: expired}` out of that state, else load fails ("claimed but has no expiry action"). Lazy: `claim_next` and `list_ready_work` sweep expired items, only in states that have such an action. A self-loop claim has no sweep; the owner's expired lease still counts until someone else claims. |
| Claim order | Own held lease (renew) → assigned to role → claim definition order → priority (child uses parent's; unset last) → natural id. |
| Readiness | Right state + claim role; not assigned to another role; no foreign live lease; claim `guards` pass (e.g. `parent-in`); every `depends-on` met (sibling edge: `satisfies-siblings`; else `satisfies-dependencies`), incl. ancestors' deps; no blocking reconcile finding. |
| Context | `context: {sections, parent}` on a state, or per role under `as`. `get_context(item, stage=<claim state>)` returns those item sections in full and an index (name, chars) of the parent's declared sections; `get_context(item, stage, section, parent=true)` fetches one declared parent section, anything else is `section-not-readable`. |
| Submit | Name the trigger, or omit it when exactly one applies. Caller must hold the lease when the item is in a claim state, unless no role on the action holds a claim (so human moves need none); own expired lease still counts until someone else claims. Output validated (schema, guards, `when`, allowed keys) → item moves, lease released (unless `keep-lease`), children/sections/relations written, effects applied, parents advanced. Any failure = every reason returned, nothing written. |
| Output | `output:` on a state is inherited by its non-claim actions; an action's own `output` replaces it. Keys: `schema`, `sections`, `activities`, `resolves`, `relations`, `children`, `items`, `feedback`. |
| Gate | `rollups.gates`: parent may enter `to` only if its direct children of `child` types are `all-in`/`any-in`/`none-in` a selector; `min` blocks the vacuous pass over zero children. |
| Advance | `rollups.advances`: when ≥ 1 child of `child` type exists and all are in `states`, fire `trigger` on the parent as role `system`. Runs after every commit, cascading up. |
| Derived state | `derived`: named condition (item in `state`, if set, and every `when` holds); same name = OR. Conditions: latest activity outcome, child quantifier, `lease: held\|free`. Read via `get_derived_state` → `{state, status, derived[]}`; `status` = first rule that holds in YAML order (null = show `state`). Informational, never moves anything. |
| Effect | Action `effects`: set `status`/`assignee`/`priority` on `self`, `children`, `siblings` or `parent`, filtered by `types`/`states`; or `record` an activity (target `related`). Also `set` any field the workflow declares under `fields:`. Values: literal or JsonLogic. Target's lease is released. |
| Hooks | `before:` commands run before the commit; a failure rejects the submit. `after:` run after it; a failure goes to `unfired`. Commands come from the catalog (`Commands:Path`). |
| Review | Output `feedback: child-items \| activity-records \| {child-items: <type>}` on a state. Output `{outcome: clean\|findings, findings: [...]}`; findings become finding-type child items or activity records on the item. Records an activity (`review-pass` default). |
| Finding | `finding-type` child from a `child-items` review. Must reach terminal before parent gates pass (reviewed sample). |
| Flag | `flag-type` child, raised by any role without an `answer` action, on any item, any state, no lease. No claim: not claimable. Humans resolve it via `submit`. |
| Ask / answer | `ask` and `answer` are reserved trigger names: no effects, never inferred by `submit` (name them), cannot be advance triggers. An agent `ask`s by submitting `items: [{type: decision, title: <question>}]`: a decision child is filed, the item parks. A human `answer`s the decision (agents may not); the advance `{child: decision, states: {class: terminal}, parent: X, trigger: resume}` fires `resume` on the parent, which returns to `origin` and keeps the lease. Question = the decision's `title`. |
| Assignment | `assign` (roles with an `answer` action) sets `assignee` to a role holding a claim on the type; that role claims it first, other roles skip it. The pin lasts until the item's next recorded transition, which clears it; an action with `keep-assignee: true` (kanban `ask`, `resume`) keeps it. Another role's claim is refused with `Item is assigned to '<role>', not '<claimer>'. Unassign it (blank assignee) or have '<role>' claim it.` |
| File scope | Types with `file-scope: true` carry globs (`scope`) set by the action that created them. The PreToolUse hook blocks edits outside the actor's one live file-scoped lease. |
| Link type | `links:` entry the workflow declares: the relation names a submit may write. Fields in [Link types](#link-types). Code names none; unknown names are refused. |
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

    Agent->>Server: submit(item, output, trigger)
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
| `get_work_item`, `query_work_items`, `get_context`, `get_derived_state`, `list_permitted_actions`, `workflow_state`, `workflow_summary`, `get_workflow`, `get_workflow_diagram`, `check_relations`, `get_role_tools`, `list_ready_work`, `get_roles` | every role |
| `claim_next` | roles holding ≥ 1 claim |
| `submit` | roles on any action (asking and answering are submits) |
| `raise_flag` | roles with no `answer` action (agents) |
| `assign` | roles with an `answer` action (humans) |
| `check_file_scope` | roles holding a claim on a `file-scope` type |

Sample (verified by starting the server): `dev` and `code-reviewer` get read tools + `claim_next`, `submit`, `raise_flag`, `check_file_scope`; `business-analyst`, `architect`, `qa` and `security-reviewer` the same without `check_file_scope`; `human` gets read tools + `submit`, `assign`. Asks and answers are `submit` calls; there are no `ask_decision`, `answer_decision` or `open_worktree` tools.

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

Other repos on the same machine use the same feed: set `AW_LOCAL_FEED` once (or keep the `~/.nuget-local` default), run `scripts/pack-local.ps1` here after a change, and give each consuming repo's `.mcp.json` the `dnx` line above. CI does not publish to a remote feed.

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
| `Hierarchy:MaxDepth` | `Hierarchy__MaxDepth` | Ancestor walk limit and nesting inside one `items` list, default 8. |
| `Hierarchy:MaxItems` | `Hierarchy__MaxItems` | Most entries in one `items` list, default 100. |
| `Reporting:MaxItems` | `Reporting__MaxItems` | Store-wide `workflow_summary` and `check_relations` scan cap, default 1000. |
| `ObsidianReading:QueryableSections` | `ObsidianReading__QueryableSections__0` | Sections `query_work_items` may regex; default none. |
| `ObsidianReading:RelationKinds` | `ObsidianReading__RelationKinds__0` | Custom relation kinds the workflow declares; default none. No longer auto-derived from the definition (identity, and so which definition, resolves per call now — declare them explicitly). |
| `LegacyReading:TypeByIdPattern` | `LegacyReading__TypeByIdPattern__0__Pattern`, `…__0__Type` | Legacy notes (no `type`): id regex → type. |
| `Worktree:RepoRoot` | `Worktree__RepoRoot` | Absolute repo path. Server starts without it, but then any workflow command using `{repo}` or `{worktree}` is unavailable and the workflow fails to load (`command-failed`). Also `Worktree:BranchPattern` (default `task/{id}`, must contain `{id}`) and `Worktree:PathPattern` (default `agents/worktrees/{id}`, repo-relative). |
| `Commands:Path` | `Commands__Path` | YAML command catalog: the allowlist of commands a workflow `before`/`after` may name. Unset = no commands. Invalid file fails startup with YAML paths. After startup the file is re-read when it changes: a valid edit applies to the next call, an invalid one (or a deleted file) keeps the last good catalog and logs a warning with the reasons. Workflows already re-load per call, so a command added to the catalog is usable at once. Format: `samples/commands.yaml` header. |
| `Hook:Timeout` | `Hook__Timeout` | Hook verb budget, default 10s. |

Startup fails (exit 1, message on stderr, nothing served) on invalid options or an empty/malformed `Workflows:` registry. A bad/missing/unknown-id token, or a workflow id whose file is missing or fails to load, no longer fails startup — it fails just that call (`internal-error`, nothing else served either).

### Worktree and commands

There is no `open_worktree` tool. A worktree is opened by a catalog command a workflow runs itself, typically `before: [open-worktree]` on a claim and `after: [remove-worktree]` on the submit that finishes the work (`samples/kanban.commands.workflow.yaml` opens it on the dev's task claim and runs lint/tests there and removes it when the review approves; `samples/commands.yaml` defines `open-worktree` and `remove-worktree`). What stays:

- Variables `{branch}` (from `Worktree:BranchPattern`), `{repo}`, `{worktree}` (from `Worktree:RepoRoot` + `Worktree:PathPattern`) usable in command args and `with` values.
- A command is loadable only if the server can run it: executable found, every `env` `from` variable set, and `Worktree:RepoRoot` set when it uses `{repo}` or `{worktree}`. Otherwise the workflow that names it fails to load with `command-failed`.

### Minting identity tokens

Identity is no longer a process-startup concern: one server process serves whichever persona's token accompanies each call. Mint one token per persona:

```sh
dotnet dnx AgentWorkflow.Mcp --prerelease --yes -- mint-token --workflow default --role dev --actor dev-1
```

Prints an HMAC-signed token (same secret as `Session:TokenSecret`; set it in the shell as `Session__TokenSecret`, the name the CLI reads) to stdout. Tokens expire after `Session:Lifetime` (default one day); mint a fresh one when it lapses. The token carries `workflowId`/`role`/`actor` as claims; the server verifies it server-side, so it's unforgeable — but it rides as a normal, visible tool-call argument (`token`), not a hidden channel, since no MCP client (including Claude Code's) lets an agent attach custom per-call metadata. **The agent must be told, in its own instructions, to pass its token as the `token` argument on every call** (see [agent-instructions.md](agent-instructions.md)); nothing forwards it automatically, and nothing server-side stops an agent from using the wrong persona's token if its instructions don't tell it not to (the persona-file-read guard that would close that gap isn't built yet).

Every listed tool declares `token` as a required string, so a client building a call from the schema includes it.

To mint for several roles at once, `mint-token --workflow <id> --roles dev,qa --actor run1` prints a JSON object `role -> token`; each token's actor is `<actor>-<role>`. Minting is never an MCP tool (an agent that could call it could mint any role): it is the CLI, the user-only `/act-as <role> <action> <item>` skill, and the `mint-role-tokens` skill for an orchestrator that gives each subagent only its own token. Whoever runs the CLI needs `Session:TokenSecret`, so keep it out of subagent environments.

`ListTools` is the one exception: the MCP protocol's `ListToolsRequestParams` carries no per-call argument at all (only a pagination cursor), so no token can ride on it either — a server with no default identity lists no tools until a `CallTool` with a valid token succeeds.

### 3. Claude Code

`samples/claude-code/` has `mcp.json` (one server entry, no role/actor args), `settings.json` (vault Write/Edit deny + `obsidian` MCP deny + PreToolUse hook + PostToolUse repeated-command nudge) and a README with install steps and live checks. Entry shape:

```json
{
  "mcpServers": {
    "workflow": {
      "type": "stdio",
      "command": "dotnet",
      "args": ["dnx", "AgentWorkflow.Mcp", "--prerelease", "--yes"],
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
- File-scope hook (dev sessions): `... dnx AgentWorkflow.Mcp --prerelease --yes -- hook pre-tool-use --role dev --actor dev-1` on `Write|Edit|MultiEdit`, same env as the server. This path still identifies itself by CLI args, not a token (it's a per-process check, not a per-call one). Exit 2 blocks. Keep the Claude Code hook `timeout` above `Hook:Timeout`.
- Repeated-command hook (any session): `... dnx AgentWorkflow.Mcp --prerelease --yes -- hook post-tool-use [--threshold 3] [--state-dir <dir>]` on `Bash` (PostToolUse). Needs no env, vault or identity. The third run of the same command in a session exits 2, so Claude Code shows the agent a nudge to script it, add it to the catalog or raise a flag; once per command. Counts live in `<temp>/agentworkflow-hook/<session>.log`. Advisory: any failure exits 0.
- Paste [agent-instructions.md](agent-instructions.md)'s short block (including the `token` argument instruction) into each agent's CLAUDE.md.
- Run the F-9 live checks (`samples/claude-code/README.md`) on a scratch vault first.

## The workflow YAML

New to it, or building one with an AI assistant: start from the [workflow cookbook](workflow-cookbook.md), one tested sample per feature (`samples/features/`).

Validated at load: the embedded `workflow.schema.json` (shape), then the tree compiler and domain invariants (reachability, claim/expiry pairing, gate/advance sanity, effect targets, command availability). Errors carry the YAML path. YAML aliases are rejected. A workflow has no `stages:`, `kind: park`, `return-to-origin`, `run:` or decision records; those are all plain actions now.

### Sample walkthrough (a reduced form of `samples/kanban.basic.workflow.yaml`)

```yaml
id: kanban
flag-type: flag
cascade: {max-steps: 50}       # optional: most state changes one submit may cause (default 50)

roles: [architect, dev, code-reviewer, human]

actions:                       # templates: a state's action of the same name inherits these keys
  claim: {lease: true}         # a claim is an action with `lease`; no `to` = take the lease in place
  ask:
    roles: claimers            # built-in set: every role that holds a claim
    to: awaiting-decision
    keep-lease: true
    keep-assignee: true
    output: {children: [decision]}
  resume: {roles: system, to: origin, keep-lease: true, keep-assignee: true}   # origin = the state before the ask
  obsoleted: {roles: everyone, to: obsolete}              # everyone = every declared role

types:
  story:
    initial: backlog
    states:
      all:                     # added to every non-terminal state of the type
        actions:
          obsoleted:           # bare name = the template as is
          cancelled: {roles: human, to: cancelled}
      backlog:
        context: {sections: [Description, Acceptance Criteria]}   # what the claim holder reads
        actions:
          claim: {roles: architect}
          ask: {roles: architect}
          architected:         # the trigger name the architect submits
            roles: architect
            to: defined
            guards: {sections-present: Description}
            output:
              schema: schemas/story-defined.json          # relative to the YAML
              sections: {technical-direction: Technical Direction}   # output key -> note section
              relations: [depends-on, blocks]
              children: [task]                            # child types the output may create
      defined:
        actions:
          started: {roles: dev, to: in-progress}          # no claim: submitted by name
      in-progress:
        actions:
          tasks-complete: {roles: system, to: in-review}  # fired by the advance below
      in-review:
        actions:
          approved: {roles: human, to: done}
      awaiting-decision:
        actions:
          resume:
      done: {kind: terminal, satisfies-dependencies: true}
      obsolete: {kind: terminal}
      cancelled: {kind: terminal}
    derived:
      - {name: in-development, state: in-progress, when: [{child: task, any-in: backlog}]}

  task:
    id-suffix: T               # child id = <parent>-T<n>
    file-scope: true
    initial: backlog
    states:
      all:
        actions:
          obsoleted:
      backlog:
        context: {parent: [Technical Direction]}
        actions:
          claim: {roles: dev, guards: {parent-in: in-progress}}   # claimable only while the story is in-progress
          ask: {roles: dev}
          submitted:
            roles: dev
            to: in-review
            output: {resolves: review-pass}                # resolves open review records
      in-review:
        satisfies-siblings: true
        output: {feedback: activity-records}               # state output: inherited by its non-claim actions
        actions:
          claim: {roles: code-reviewer}
          ask: {roles: code-reviewer}
          approved: {roles: code-reviewer, to: done, when: {outcome: clean}}
          changes-requested: {roles: code-reviewer, to: backlog, when: {outcome: findings}}
      awaiting-decision:
        actions:
          resume:
      done: {kind: terminal, satisfies-dependencies: true, satisfies-siblings: true}
      obsolete: {kind: terminal}

  decision:                    # filed by `ask`, answered by a human
    id-suffix: D
    initial: open
    states:
      open:
        actions:
          answer: {roles: human, to: answered, output: {sections: {answer: Answer}}}
      answered: {kind: terminal, satisfies-dependencies: true}

  flag:                        # no claim: not claimable
    id-suffix: F
    initial: open
    states:
      open:
        actions:
          resolved: {roles: human, to: resolved}
          superseded: {roles: human, to: superseded}
      resolved: {kind: terminal, satisfies-dependencies: true}
      superseded: {kind: terminal}

children:                      # allowed parent -> child types; "*" = any parent
  - {parent: story, child: [task, decision]}
  - {parent: task, child: decision}
  - {parent: "*", child: flag}

rollups:
  gates:
    - {parent: story, to: done, child: task, all-in: {class: satisfies-dependencies}}
    - {parent: story, to: in-progress, child: task, all-in: backlog, min: 1}   # at least one task, none started
  advances:
    - {child: task, states: {class: satisfies-dependencies}, parent: story, trigger: tasks-complete}
    - {child: decision, states: {class: terminal}, parent: story, trigger: resume}
    - {child: decision, states: {class: terminal}, parent: task, trigger: resume}
```

This reduced version (four roles; story, task, decision, flag) loads as is. The real sample adds business-analyst and QA states, `code-review`/`security-review`/`finding` types with their gates and advances, and output schemas for every claim. Where the reduced gates and advance above use `satisfies-dependencies` and `backlog`, the real sample uses explicit lists so obsolete counts: `done` gate and `tasks-complete` advance on `[done, obsolete]`, `test-planned` gates on `[backlog, obsolete]` / `[pending, obsolete]`; `obsolete` still does not satisfy dependencies. Reduced flow: architect claims a backlog story (reads Description, Acceptance Criteria), submits `architected` with Technical Direction and tasks → dev submits `started` (gate: ≥ 1 task, all in `backlog`) → dev claims tasks (only while the story is `in-progress`) and submits `submitted` → code-reviewer claims and approves or bounces → advance fires `tasks-complete` on the story → human `approved` → `done` (gate: every task satisfies dependencies). Any claimer can `ask`; the human `answer`s the decision child and the asker resumes where it was.

```mermaid
stateDiagram-v2
    direction TB
    [*] --> backlog
    backlog --> backlog: architect / claim
    backlog --> defined: architect / architected
    backlog --> awaiting_decision: architect / ask
    awaiting_decision --> backlog: system / resume (origin)
    defined --> in_progress: dev / started
    in_progress --> in_review: system / tasks-complete
    in_review --> done: human / approved
    backlog --> obsolete: everyone / obsoleted
    defined --> obsolete
    in_progress --> obsolete
    in_review --> obsolete
    backlog --> cancelled: human / cancelled
    defined --> cancelled
    in_progress --> cancelled
    in_review --> cancelled
    done --> [*]
    obsolete --> [*]
    cancelled --> [*]
```

`get_workflow_diagram()` renders the real diagram straight from the loaded YAML; use it after editing the definition instead of hand-updating one.

### Link types

`links:` is the catalog of relations a submit may write (`relations`, child `depends-on`). Each entry:

| Field | Meaning |
|---|---|
| `name` | The stored relation name. Unique; frontmatter key on the source note. |
| `sources`, `targets` | Item types that may start / end it. Declared types only. |
| `cardinality` | `one`: a source holds at most one target. `many`: any number. |
| `cycles` | `false`: a submit that would close a cycle is refused (walk bounded; past the bound it is refused too). |
| `inverse` | How the target sees it. Must collide with no name or other inverse. |
| `blocking` | `true`: the source cannot be claimed until each target is met (below). |

```yaml
links:
  - {name: depends-on, sources: [task], targets: [task, story], cardinality: many, cycles: false, inverse: required-by, blocking: true}
  - {name: blocks, sources: [task], targets: [task], cardinality: many, cycles: false, inverse: blocked-by}
```

- Stored once: the relation lives on the source note only. `get_work_item` on the target lists it under the `inverse` name, found by query. Remove or change the source link and both views change; there is no second record to edit.
- Notes that stored both `depends-on` and `blocks` for one relationship still load; read shows it once per side. Nothing is rewritten.
- A submit that names an undeclared link, a wrong source or target type, exceeds `one`, or closes a forbidden cycle is refused (`rejected`) and nothing is stored.
- A new link type is a YAML edit only: any non-reserved frontmatter list of wikilinks whose key is in the catalog reads as a relation; undeclared keys are ignored.
- The shipped samples (`kanban.basic`, `advanced`, `commands`, `reviewed`) declare `depends-on` (inverse `required-by`, `blocking: true`) and `blocks` (inverse `blocked-by`).

**Two-tier dependency rule.** A `blocking` edge is judged by one state class, chosen by where the target sits:
- Target has the same non-null parent as the source (sibling edge): the target's state must be in `satisfies-siblings`.
- Any other target: its state must be in `satisfies-dependencies`.
- Readiness approximates "same work item" by same parent.

Worked example, from `samples/kanban.reviewed.workflow.yaml` (the other three kanban samples declare the same for `task`; `samples/claude-code` ships plugin docs and config, no workflow YAML, so declares none):

```yaml
task:
  states:
    in-review:
      satisfies-siblings: true          # no satisfies-dependencies
    done: {kind: terminal, satisfies-dependencies: true, satisfies-siblings: true}
```

- Task B `depends-on` task A, both under story S: B is claimable once A is `in-review` or `done`.
- Task B `depends-on` task C under another story: B waits until C is `done`; `in-review` does not count.
- To get "same work item at `in-review`, cross item at `done`", mark `in-review` `satisfies-siblings` only and `done` both. Mark `in-review` `satisfies-dependencies` and the cross-item edge also releases at `in-review`.
- `finding` `fixed` has both flags; `obsolete` has neither.

### Output map

Submit `output` top-level keys allowed for an action (`workflow_state` shows them as `requires.keys`). A state's `output` is inherited by its non-claim actions; an action's own `output` replaces it whole.

- `output.sections` keys: string → replaces that note section.
- `activities`: `[{kind, outcome, note?}]`, `kind` in `output.activities`.
- `relations`: `{<kind>: [ids]}`, kind in `output.relations`. Every target (here and in a child's `depends-on`) must be the id of an item that already exists: an unresolved one is refused with `not-found` at its output path and nothing is written. In `children` a same-submit child cannot be a target (no id yet); in `items` use `"@key"`.
- `children`: `{<type>: [{id?, title, scope?, depends-on?, sections?}]}`, type in `output.children`. `id` of an existing child this action created (still in initial state) updates it; otherwise new (needs `title`). `scope` only for `file-scope` types.
- `items`: `[{key?, type, id?, parent?, title, scope?, sections?, <link>?: ["@key" | id]}]`, `type` in `output.children`; one list for new and revised entries, alongside or instead of `children` (which is the same entries without a key).
  - `key`: `[A-Za-z][A-Za-z0-9_-]{0,63}`, unique within the submit, never stored; a keyed entry without `id` creates. `id` without `key` revises, same rules as `children`; both on one entry is refused. A revised entry cannot use keys, markers or `parent`.
  - `parent`: omitted or the submitting item's id = under the submitting item; `"@key"` = under another new entry (must be an allowed parent of the type per `children:`). Another existing item as parent is refused. Entries may be listed in any order; parents are stored first.
  - Links (`depends-on` or any declared link name) take `"@key"` or an existing id. A key resolves to the id allocated in this submit, so sibling dependencies can be filed together; type, cardinality and cycles are checked as for ids.
  - `{@key}` in a title or section text expands to the allocated id, also in the submitting item's own sections written by this submit. Backslash before it (`\{@key}`) keeps it literal; bare braces are never markers.
  - Refused with the entry's key in the message and nothing stored: unknown key (link, parent or marker), duplicate key, bad key or marker, cycle, type not in `output.children`.
  - Top-level new entries take ids from one reservation on the submitting item; children of a new parent are numbered from 1 per type under it. Notes keep the same format: no key or placeholder is stored.
  - The submit result carries `warnings`: `[{entry, message, matches}]` when a new entry repeats the title (ignoring case and whitespace) of an open item of the same type. The entry is still stored.
- Review: `output.feedback` (`child-items` | `activity-records` | `{child-items: <type>}`; bare `child-items` uses `finding-type`) turns on `outcome` (`clean`|`findings`) and `findings` (child-items: `[{title, depends-on?, sections?}]`; activity-records: `[{title, text}]`). `findings` outcome needs ≥ 1 finding; `clean` needs none.
- Review `note`: optional non-blank string on a review action, stored as the review activity's note. A `clean` review carries its non-blocking findings (warnings, nits) there, so the item advances and they stay on record; blockers go in `findings`. Rejected as an unknown key on any other action. Severity is a `[blocker]`/`[warning]`/`[nit]` title prefix by role instruction, not enforced.
- Fields read by `when` or `fields-present` guards.
- `output.schema` (JSON Schema 2020-12, path relative to the YAML) validates the whole object. Blank strings are always rejected.

### Guards

Keyed map on an action: `guards: {sections-present: Description, no-unresolved: [review-pass]}`.

| Name | Args | Checks |
|---|---|---|
| `sections-present` | section names | Item has non-empty sections (judged before output). |
| `fields-present` | output field names | Output carries the fields. |
| `no-unresolved` | activity kinds (none = any kind) | Item has no open activity of those kinds; one violation per open record, targeting its ref or kind. Evaluated on submit; not yet in claim readiness. |
| `parent-in` | state name or list (any of) | Parent is in one of the states. On a claim it is checked in readiness (item not claimable otherwise). |
| `max-entries` / `min-entries` | `[state, count]` (count is a number) | Item has entered `state` fewer than / at least `count` times, from its transition history. Cap a review loop with `max-entries` on the bounce and `min-entries` on an escalation action (`samples/features/12-bounce-cap.workflow.yaml`). |
| `scope-within` / `scope-outside` | one path-set name (declared under `path-sets`) | The item's declared file scope is entirely inside / not entirely inside the named set. Every scope glob is matched as a literal path against the set's patterns; an empty scope is never inside. A name `path-sets` does not declare fails the definition load. |
| `output-schema` | one schema path | Output validates against it. `output.schema` adds it automatically; declare it only to name it explicitly. |

Guards on a claim are claim guards: `claim_next` and `list_ready_work` skip an item whose claim guards fail, and `claimBlockers` says why.

### Path sets and the docs-only route

- `path-sets:` at the workflow root maps a name to glob patterns: `path-sets: {docs: ["docs/**/*.md", "*.md"]}`. Change the patterns in the YAML; no product change.
- Judged on the task's declared `scope`, not the diff. Each scope glob is tested as a literal path, so name extensions as well as folders: `docs/**/*.cs` would match `docs/**`.
- The four `samples/kanban.*.workflow.yaml` route a claimed task (state `backlog`) with `submitted-light` (dev, to `done`, guard `scope-within: [docs]`, skips code and security review) or `submitted` (guard `scope-outside: [docs]`, full review). Any scope path outside the set, including a comments-only edit in code, takes the full route. Story-level code-review and security-review are unaffected.

### Bounce cap

- Every review bounce in the four sample workflows carries `max-entries: [<review state>, 3]`; once the item has entered that state 3 times, `changes-requested` is refused and the reviewer fires `escalated` (guard `min-entries: [<review state>, 3]`) to `awaiting-decision`, where a human decides. Change the `3` in the YAML to change the cap.
- The cap counts entries into each review state, so it is per stage, not per item. A `resume` back into the state also counts.

### Send-back report

- `workflow_send_backs(item_id?, from?, to?)` (read-only): review activities with outcome `findings`, counted `byStage` (`type`, `stage` = the state the review left, `unknown` if no transition matches, `count`) and `byItem` (`id`, `count`, most first). `item_id` limits it to one item (count 0 when never sent back); `from`/`to` (ISO 8601, inclusive) filter by review time. `truncated: true` when the scan hit `Reporting:MaxItems`.
- Computed from existing activities and transitions; writes nothing, so reruns are identical.

### Custom fields

- `fields:` at the workflow root maps a name to `text`, `number` or `flag`. Names: lowercase letters, digits, `-`; built-in keys (`status`, `priority`, `lease`, ...) are refused.
- Stored as scalar frontmatter keys. An effect `set`s one (`{target: self, set: {urgent: false}}`); the value must match the type, else the submit is refused and nothing is written.
- Read in JsonLogic as `{var: item.<name>}` / `{var: target.<name>}`; filter with `query_work_items` `fields: {team: platform}` (equality, matched in memory after the store's search).
- Not settable on child creation (`output.children`); use an effect. Sample: `samples/features/13-custom-fields.workflow.yaml`.

### How to

- **Add a type**: `types.<name>` with `initial` and `states`; `id-suffix` if it is ever a created child; add `children` rules for its parents; add a `claim` action to make it claimable.

  ```yaml
  spike:
    id-suffix: S
    initial: open
    states:
      open:
        actions:
          claim: {roles: architect}
          answered: {roles: architect, to: done}
      done: {kind: terminal, satisfies-dependencies: true}
  ```

- **Add a claim**: an action named `claim` (inherits the `claim` template) or any action with `lease`, on a non-terminal state. New role name in `roles:` = new session role. Optional `lease` (ISO 8601), `context`, `guards`, `before`.
- **Claim into another state**: `claim: {roles: architect, to: designing, lease: PT4H}` needs a system action with `when: {lease: expired}` in `designing`; without it load fails ("claimed but has no expiry action").

  ```yaml
  backlog:
    actions:
      claim: {roles: architect, to: designing, lease: PT4H}
  designing:
    actions:
      expire: {roles: system, to: backlog, when: {lease: expired}}
      architected: {roles: architect, to: defined}
  ```

- **Per-role variants**: `as: {<role>: {...}}` on a state (context) or an action (e.g. `lease`) overrides it for that role. `uses: <template>` borrows a template under another name.

  ```yaml
  backlog:
    as: {architect: {context: {sections: [Description]}}}
    actions:
      claim: {roles: [dev, architect], as: {dev: {lease: PT30M}}}
      dropped: {uses: obsoleted, roles: [human]}
  ```

- **Add a gate**: `rollups.gates: [{parent, to, child, all-in|any-in|none-in, min?}]`. Blocks the parent's move into `to`; shows up as a `blockers` entry in `workflow_state`.
- **Add an effect** (JsonLogic): on an action:

  ```yaml
  started:
    roles: dev
    to: in-progress
    effects:
      - target: children
        types: [task]
        states: backlog
        set: {priority: {if: [{"==": [{var: target.priority}, null]}, 2, {var: target.priority}]}}
  ```

  - `set` fields: `status`, `assignee`, `priority`. `self` can't set `status`.
  - Value: scalar = literal; object = JsonLogic. Operators: `var`, `if`, `==`, `!=`, `===`, `!==`, `<`, `<=`, `>`, `>=`, `and`, `or` (narrow with `Workflow:ExpressionOperators`).
  - `var` roots: `item`, `target`, `parent`, `children`, `siblings` (each `{id, type, status, assignee, priority, parent}`), `output`.
  - Literal `status` needs a `roles: system` action from every selected state; targets' gates apply; target leases are released. A `status` effect can reach an `all`-provided action only if its roles include `system`:

  ```yaml
  all:
    actions:
      cancelled:
        roles: human
        to: cancelled
        effects: [{target: children, types: [task], states: {class: non-terminal}, set: {status: obsolete}}]
  # task:  all: {actions: {obsoleted: {roles: [everyone, system]}}}
  ```

  - `system` actions may declare `effects` of their own (an item an effect moves fires them). A `system` action with `when` is never an effect route (effects have no output); `ask`/`answer` may not have effects.
  - A submit plans its whole cascade (effects, effects of moved items, parent advances) before writing. Each item may change state once per submit (`cascade-cycle`), and the total is capped by `cascade.max-steps` (`cascade-limit`; the message lists the steps). Either refuses the submit and writes nothing; `record`/`related` writes are not counted, only state changes. `submit(..., dry_run: true)` returns the planned steps and writes nothing.
  - Writes are still one note at a time, not atomic: if a write fails after the item commits, the rest of the advances stop and `unfired` says why.

- **Leave a record on related items**: an effect may `record` an activity instead of (or with) `set`. Target `related` follows one relation of the firing item (`relation:` required, and only valid with `related`). The record's `ref` is the firing item's id; a re-fire adds nothing while an open record of that kind and ref stands. Written in the same operation as the transition.

  ```yaml
  submitted:
    roles: dev
    to: in-review
    effects:
      - {target: related, relation: blocks, record: {kind: dev-note, outcome: upstream-submitted, note: optional}}
  ```

- **Require a submit to name each record it resolves**: `output.resolves` entries are a kind, `{kind, cite: each}`, or a list of either. Bare kind = resolve every open record of it. `cite: each` = submit must carry `resolved: [<ref>...]` naming every open record of that kind, else refused.

  ```yaml
  output: {resolves: [review-pass, {kind: dev-note, cite: each}]}
  ```

- **Review with findings as child items**: `output: {feedback: child-items}` on the review state (type from `finding-type`, or `{child-items: <type>}`), a `finding-type` type whose states can reach terminal, and the type listed under `children`.

  ```yaml
  finding-type: finding
  # types.finding: id-suffix R, initial open, claim dev, `fixed` -> terminal
  # children: {parent: task, child: [decision, finding]}
  # task.states.in-review.output: {feedback: child-items}
  ```

- **Run a command around an action**: `before: [...]` runs before the commit (a failure rejects the submit); `after: [...]` runs once it is committed (a failure is reported in `unfired`, never rolls back, and the command may not `records` an activity). Entries are a bare catalog name, or `{command: <name>, with: {<input>: <template>}}`. `before` also works on a claim. Commands live in the catalog YAML (`Commands:Path`), not the workflow. An unknown command, missing required input, unknown input, or a command whose requirements are unmet (see [Worktree and commands](#worktree-and-commands)) fails load with `command-failed`. `keep-lease: true` keeps the holder's lease through the action (default: any non-claim action releases it).

  ```yaml
  submitted:
    roles: dev
    to: in-review
    before: [lint, run-tests]
  approved:
    roles: code-reviewer
    to: done
    before: [{command: merge-branch, with: {ref: "{branch}"}}]
  ```

  Catalog:

  ```yaml
  commands:
    merge-branch:
      executable:
        name: git
        args: [-C, "{repo}", merge, --no-ff, {if: message, args: [-m, "{message}"]}, "{ref}"]
      inputs:
        ref: "(?!-)[A-Za-z0-9][A-Za-z0-9/_.-]*"                       # bare pattern = required
        message: {pattern: "(?!-)[A-Za-z0-9._:,()/-]{1,120}", required: false}
      env: [PATH, HOME, GIT_TERMINAL_PROMPT: "0"]
      records: merge
  ```

  - `executable`: name alone, or `{name, args}`. Never a shell.
  - `args`: ordered list. Conditional group: `{if: input, args: [...]}`, `{unless: input, ...}`, `{if: {input: x, equals: v}, ...}`.
  - `unless: {exists: "<path template>"}` at command level skips the whole command when the path exists (idempotent setup, e.g. `open-worktree`).
  - `inputs`: bare pattern = required; `{pattern, required: false, default}` = optional. Value must match the pattern fully and not start with `-`. Optional input without default may only appear in a group guarded by `if` on it. A `with` template with no value counts as unset.
  - `env`: only variables the child gets. `NAME` = pass through; `NAME: value` = literal; `NAME: {from: SERVER_VAR}` = remap (must be set at startup, else the command is unavailable and load fails).
  - `timeout` (`30s`/`2m`/`1h`, default `2m`), `max-output` (chars, tail kept, default 4000), `working-directory` (template), `records` (activity kind written on success).
  - Runs in list order after the action is planned, before any write. Non-zero exit or timeout = `command-failed` + output tail; nothing written. Success with `records` adds a `clean` activity (note = output) in the same write.
  - Variables: `{item.id}` `{item.type}` `{item.state}` `{actor}` `{branch}` `{repo}` `{worktree}` (`{repo}` and `{worktree}` need `Worktree:RepoRoot`), `{output.<key>}` (string fields), plus inputs. Values are never re-expanded.
  - Retries re-run commands: make them idempotent.
  - Landing a story: with the command-enabled `kanban.reviewed` workflow, `landed` at `merging` runs `merge-branch` (ref `agents/worktrees/<story id>`) in `Worktree:RepoRoot`, the repo's checked-out branch, not the story worktree. The dev submits `{}`; the catalog records the `merge` activity. A story sharing another story's branch cannot land this way (its ref does not exist).

Check after editing: restart a server (load errors print with YAML paths) and call `get_workflow(full=true)` (json) or `get_workflow_diagram` (mermaid).

## Day-to-day

- **Where things stand**: `workflow_summary()` → per type/state counts, live/expired leases, transitions; `from`/`to` (ISO date/time, inclusive) filter transitions; `truncated: true` past `Reporting:MaxItems`.
- **Dangling links**: `check_relations()` → read-only lint of stored links: `findings` of `dangling-relation` (target matches no item), `missing-parent`, `unknown-parent`; obsolete items included; empty `findings` = clean; `truncated: true` past `Reporting:MaxItems`.
- **One item**: `workflow_state(item_id)` → state, role, lease (holder, expiry, live), assignee, priority, `moves` (per trigger: `permitted`, `blockers` = what stops it now, `requires` = schema/fields/when/keys the submit needs), `claimBlockers`, children, history.
- **The workflow**: `get_workflow(type?, full?)` (json; an outline by default, `full=true` for guards, effects, gates, advances and derived rules; the full payload on `kanban.reviewed` measures about 41,000 chars, the outline about 16,000) or `get_workflow_diagram(type?)` (one `stateDiagram-v2` per type, paste into an Obsidian ```` ```mermaid ```` block).
- **What's ready to claim**: `list_ready_work(role)` → every item ready for that role, in claim order, without leasing any of it. Also sweeps expired leases in states that have an expiry action.
- **Answer decisions**: an agent's `ask` files a `decision` child and parks the asker. Find open ones with `query_work_items {"fields": {"type": "decision", "status": "open"}}`; the question is the decision's `title` (`get_work_item`); answer with `submit(decision, {"answer": "..."}, "answer")` (the sample's answer output key maps to the `Answer` section). The asker resumes on its own (rollup advance fires `resume`); nothing else to do.
- **Resolve flags**: `query_work_items {"fields": {"type": "flag", "status": "open"}}` → `submit(item, {}, "resolved")` or `"superseded"`.
- **Approve**: `submit(story, {}, "approved")`.
- **Cancel an obsolete task or review (human)**: `submit(task, {}, "obsoleted")` (also `code-review`, `security-review`). In the kanban samples only `human` can (stage roles get `role-denied`; the trigger is not in their permitted actions). The item ends `obsolete` and its open findings (`wont-fix`), decisions (`obsolete`) and flags (`superseded`; advanced: `wont-fix`) end with it; a held lease is dropped. Obsolete counts as finished for the story's `done`/`test-planned` gates and `tasks-complete`, so cancelling the last open task can advance the story. It does not release dependants: a task depending on an obsolete one stays blocked (`dependency-unmet`); fix its `depends-on` by hand.
- **Cancel a story (human)**: `submit(story, {}, "cancelled")` terminates the story and every open descendant in one action (tasks and reviews `obsolete`, findings `wont-fix`, decisions `obsolete`, flags `superseded`, or `wont-fix` in the advanced sample); already-finished items stay as they are. Agents cannot cancel. Each swept holder loses its lease and its next write fails with `illegal-transition`. Story `obsoleted` is still gated: every child must be terminal first.
- **Cascade size**: a cancel counts the story and every open descendant as steps against `cascade.max-steps` (samples: 200). A bigger tree is refused whole (`cascade-limit`, nothing written): cancel subtrees first (obsolete the big tasks, then the story) or raise `cascade.max-steps`.
- **Restart after upgrading**: a running server keeps the workflow it loaded; the cancel/obsolete rules above apply to a deployment only after its workflow YAML is updated and the server restarted.
- **Design-review bounce (reviewed and commands samples)**: `changes-requested` on a story in `design-review` also obsoletes its open tasks, code-reviews and security-reviews (the architect resubmits a fresh set). Consequences: work in progress on those tasks is lost and their leases dropped; an architect cannot revise a swept child by id (a resubmit without ids creates the new set).
- **Leases**: a submit from a claim state needs the caller's lease, unless no role on the action holds a claim. So `human` moves (flag `resolved`, decision `answer`, story `cancelled`) need no lease. A claim takes the lease itself; a claim into another state needs a system expiry action (see Concepts).
- **Direct work**: `assign(item, role)`; blank assignee unassigns. State and lease unchanged. The assignment is cleared at the next transition unless that action declares `keep-assignee: true` (like `keep-lease`). A claim that stays in its state is no transition, so the pin survives it.
- **Stale lease**: wait for expiry; the next `claim_next` (or `list_ready_work`) sweeps it back where the workflow has an expiry action, otherwise the next claim takes it.

## Troubleshooting

Tool errors: `{"violations": [{"code", "message", "target"}]}`.

| Code | Cause | Fix |
|---|---|---|
| `store-unavailable` | Obsidian closed, plugin off, wrong URL/key, cert mismatch, timeout. | Check Obsidian + plugin; `curl -k -H "Authorization: Bearer $OBSIDIAN_TOKEN" https://127.0.0.1:27124/`; check thumbprint. Details in server stderr. |
| `precondition-failed` | Note changed between read and write (token mismatch). Nothing written by that step. | Re-read and retry. |
| `not-ready` / `dependency-unmet` / `lease-held` | Claim/submit readiness unmet. | `workflow_state(item)` → `claimBlockers`/`blockers`. |
| `no-ready-task` | Nothing claimable; each candidate's reasons follow. | Read the listed reasons. |
| `ambiguous-transition` | Several triggers apply to the output. | Pass `trigger` (see `list_permitted_actions`). `ask` and `answer` are never inferred: always name them. |
| `illegal-transition` / `role-denied` / `guard-failed` / `schema-invalid` / `rollup-blocked` | Move not allowed, wrong role, guard, output invalid, gate unmet. | `workflow_state(item)` → `moves[].requires`/`blockers`. |
| `cascade-cycle` / `cascade-limit` | A submit would move one item twice, or exceed `cascade.max-steps`. Nothing written. | Message lists the steps; `submit(..., dry_run: true)` to preview; fix the effects/advances, cancel subtrees first, or raise `cascade.max-steps`. |
| `command-failed` | At load: command not in the catalog, bad inputs, executable missing, `from` env var unset, or `{repo}`/`{worktree}` used with no `Worktree:RepoRoot`. At submit: non-zero exit or timeout of a `before` command (nothing written). | Message names the cause; fix catalog/config, or read the output tail. |
| Load error "claimed but has no expiry action" | A claim moves the item to another state but that state has no `roles: system`, `when: {lease: expired}` action. | Add the expiry action (see How to). |
| `legacy-format` | Note has no `type` frontmatter (legacy layout). Read-only until migration (T16). | Don't write it via the server. |
| `unfired-rollup` (warning) | An advance's condition holds but its trigger didn't fire (crash, race, a failed write). | Inspect with `workflow_state(parent)`; submit `unfired` lists skipped steps (also failed `after` commands). |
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
