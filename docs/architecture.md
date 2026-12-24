# Server architecture

How the server is built: projects and their fitness tests, request flows, the engine model and the store layouts. Build and test: [dev-setup.md](dev-setup.md).

## Architecture

- `net10.0`, `TreatWarningsAsErrors`, nullable, shared in `Directory.Build.props`. Solution: `AgentWorkflow.slnx`.
- Stateless: every call reads the store. The work-item store (a folder of JSON files, or an Obsidian vault) is the source of truth.
- Process-neutral: types, states, triggers, roles and link names come from the workflow YAML. Code names none of the sample's.

| Project | Path | References | Holds |
|---|---|---|---|
| Core | [`src/AgentWorkflow.Core`](../src/AgentWorkflow.Core) | nothing | `Contracts/` (items, facets, plans, `Outcome<T>`/`Violation`, store ports), `Definitions/` (`ProductYamlLoader`, `YamlCompiler`, constraint checks), `Commands/` (built-in and catalog commands, JsonLogic), `Planning/` (`Engine`, `Planner`, executors, `Dispatcher`, `ItemCreation`) |
| Stores | [`src/AgentWorkflow.Stores`](../src/AgentWorkflow.Stores) | Core | `FileSystem/` (`FileStateStore`, `FilePlanLog`), `Obsidian/` (`ObsidianStore` over the `obsidian` command line, note codec, `ObsidianLayout`) |
| Application | [`src/AgentWorkflow.Application`](../src/AgentWorkflow.Application) | Core | Use cases and contracts every interface shares: `Flows/`, `Tools/` (the `[Tool]` methods, `ToolReply`, `ToolAccess`, `ToolArguments`, `ItemScope`), `Views/`, `Primitives/`, `Security/`, `Scoping/`, `Hooks/`, `Commands/`, `Worktrees/`, `Workflows/`, `Telemetry/`, `Files/` |
| Composition | [`src/AgentWorkflow.Composition`](../src/AgentWorkflow.Composition) | Core, Application, Stores | The wiring every host shares: `WorkflowComposition.AddAgentWorkflowServices`, `HostBuilders` (env file), `StoreModules`, `EngineComposition`, identity options and sources, `ToolCatalog`, the one call path `ToolCalls`, telemetry and call-log wiring. The only project that names Stores |
| Mcp | [`src/AgentWorkflow.Mcp`](../src/AgentWorkflow.Mcp) | Core, Application, Composition | The MCP server executable: stdio host and an adapter that lists the catalog's tools and hands each call to `ToolCalls`. No tool logic, no command dispatch |
| Cli | [`src/AgentWorkflow.Cli`](../src/AgentWorkflow.Cli) | Core, Application, Composition | The `aw` executable (below) |

Other folders: `tests/` (`AgentWorkflow.Core.Tests`, `AgentWorkflow.Stores.Tests`, `AgentWorkflow.Tests`), `samples/` (workflow YAML, `commands.yaml`, `schemas/`, `claude-code/`), `tools/ProbeTool` (child process the tests spawn).

`aw` holds:

- Tool verbs: `tools`, `call`, `mint`, `list`, `get`, `context`, `claim`, `submit`, `assign`, `create`, `workflow`, `summary`, `plans`, `resolve-plan`, `resume-plans`. They call `ToolCalls` in-process, the same path the server uses, and reference no MCP package.
- Host commands: `setup`, `mint-token`, `validate-workflow`, `diagram`, `hook`, `run`, `dashboard`, `improve`, `version`.
- The run loop (`Orchestration`), agent adapters (`Agents`) and the dashboard.
- `McpLaunch` starts the Mcp executable, only for the agents `run` starts and the entries `setup` writes.

```mermaid
graph TD
    Mcp["Mcp<br/>stdio host, tool adapter"]
    Cli["Cli<br/>aw command, run loop, agents, dashboard"]
    Composition["Composition<br/>config, store, engine and tool wiring"]
    Application["Application<br/>flows, tools, views, tokens, telemetry"]
    Stores["Stores<br/>file and Obsidian stores"]
    Core["Core<br/>contracts, engine, commands, loader"]

    Mcp --> Composition
    Mcp --> Application
    Cli --> Composition
    Cli --> Application
    Composition --> Application
    Composition --> Stores
    Application --> Core
    Stores --> Core
```

### Fitness tests

In `tests/AgentWorkflow.Tests/Architecture/`:

| Test | Checks |
|---|---|
| `LayerDependencyTests` | References match the table |
| `CompositionRootTests` | Only Composition names Stores |
| `ProcessNeutralityFitnessTests`, `LinkNeutralityFitnessTests` | No source names a sample process value or link name |
| `StoreIsolationFitnessTests`, `StoreWriteFitnessTests` | Obsidian text stays in its adapters; file writes use temp-and-rename |
| `CertificateValidationFitnessTests` | No certificate validation hook |
| `RunLoopFitnessTests`, `ItemScopeFitnessTests`, `RoleGateFitnessTests`, `FailureReportingFitnessTests` | Run loop, item scope, role gate and failure codes each have one owner |
| `CoreNamespaceEdgeTests` | Namespace edges inside Core |
| `CriteriaSingleDefinitionTests` | Criterion syntax, review fields and coverage rule defined once |
| `ToolSurfaceFitnessTests`, `ArgumentFitnessTests`, `TokenFailureFitnessTests` | Tool surface, argument handling, token failures |
| `CliBoundaryFitnessTests` | Cli and Mcp never reference each other; Cli never launches itself as the server |
| `WorkflowCompositionFitnessTests` | Shared wiring names no MCP SDK type; `run`, `dashboard` and `hook` compose through the shared method |
| `SolutionStructureTests` | Exactly the six source projects, the test projects and `tools/ProbeTool` |

## Key flows

### Startup

1. Options validate first ([configuration](configuration.md)): one `Workflows:` entry with a `Path`, `Store:`, the `Session:` public key, `Reporting:`, and in connection mode `Identity:Credential`.
2. The `EngineStartup` hosted service builds the `EngineWorld`: loads the workflow and command catalog, opens the store.
3. In the background, so a slow store never delays the MCP handshake, `world.Audit` lists the store once and logs a warning for each stored item that breaks a constraint. Link and unique checks read that one listing.
4. Any failure exits 1 with the reason on stderr. No transport starts.

Identity (role, actor, workflow id) resolves per call through `IIdentitySource`, one per process, chosen by `Identity:Mode`:

| Mode | Source | Behavior |
|---|---|---|
| Argument | `ArgumentIdentity` | Reads each call's `token` |
| Connection | `ConnectionIdentity` | Returns the claims of the credential checked at startup; re-checks its expiry per call |

Composition:

- `WorkflowComposition.AddAgentWorkflowServices` wires the engine, store, config and identity options (`IdentityOptions.cs`) with no MCP SDK type. `run`, `dashboard` and `hook` use only it.
- `ServerComposition.AddAgentWorkflowServer` adds `IIdentitySource`, the tools and the call filters on top, for the server.
- The server verifies tokens with an ES256 public key. Only minters load the private key: `mint-token`, `aw mint` and `run`. No MCP tool signs.

### Definition load

`EngineWorld.Load` in `Application/Flows`; `EngineWorld.Register` registers the flows.

```mermaid
flowchart LR
    Y["YAML"] --> T["YamlTree<br/>aliases rejected"]
    T --> L["ProductYamlLoader"]
    L --> C["YamlCompiler"]
    C --> K["load-time checks"]
```

- `ProductYamlLoader` reads the type, state, action, link, create and `holds` keys and the `parts:` table. Each part is a JSON Schema plus the `aw-` vocabulary in `Commands/MetaSchemas/agentworkflow.json`. Removed keys are refused with a pointer to the replacement.
- `YamlCompiler` lowers templates, `uses`, `shared`, per-role `as`, lease and return rules to actions made of commands.
- Load-time checks: reachability, lease pairing, command availability, every write names a declared part.
- A file that fails any check returns every violation found, not the first.
- Output schemas (`output.schema`) are paths relative to the YAML.

### Tool call

The MCP server and the `aw` verbs both end in `ToolCalls.InvokeAsync`, so a call gets the same answer and refusals from either.

The MCP adapter first answers a name the build does not serve as a protocol-level unknown tool. Then `ToolCalls` runs, in order:

| Step | Owner | Refusal |
|---|---|---|
| Identity | `IIdentitySource` reads the `token` argument, verifies it, stashes a `RequestContext` in the call's DI scope | `invalid-token`, reason `Missing`/`Malformed`/`Expired`/`Unrecognised` |
| Role gate | `ToolAccess.Check` | `role-denied` for a tool not in the role's surface |
| Item scope | `ItemScope.Refusal` (the token's item scope) | per rule |
| Argument check | `ToolArguments.Check` against the tool's input schema | `invalid-argument`: names the argument, what was received, the expected parameters |
| Tool | the `[Tool]` method | |
| Record | the call is recorded | |

- A JSON binding error becomes `rejected`. Any other exception becomes `internal-error` with message `Unexpected failure: <exception message>`; the call token is redacted to `[token]`, the stack trace goes only to the log.
- The call's flows resolve the workflow (via `Workflows:<id>:Path`) and the actor from the request context, lazily.
- A flow returns `Outcome<T>`. `ToolReply.From` makes one JSON text, or an error reply for a violation. The MCP adapter wraps it in one `TextContent` block (`isError` for a violation).
- `ListTools` has no per-call argument channel, so it lists every tool of the launch profile for any caller. Role access is enforced on the call.

### Read

- `get_item` and `get_context` read the item (for context also the parent and the stage's parts) through `EngineReader`, generically from the definition's parts (`DefinitionReads`: label, inline parts, any part as text).
- `get_item` lists the moves available to the caller (`Available`) with blockers (`claimBlockers`, `moves[].blockers`), plus the type's `derived` labels.
- `query_work_items` filters by system fields, part values, relations and part-text patterns (linear-time regex with a timeout) over `IItemIndex`.

### Claim

`claim_next`:

1. Search each claim state of the caller's claim routes. Order the candidates: held first, then lower priority, older created-at, id, across all the caller's claim routes (`ClaimQueue`, `ItemOrder.Default`).
2. Skip items whose `claim` is refused: a link guard such as `deps-satisfied` is false, or a lease is held.
3. Fire the claim action.

- A lease past due is expired by the host scan (`Dispatcher.ExpireLeases`), which raises `lease-expired` to the item.
- The expiry scan asks the store only for items holding `lease-expires` (`ItemFilter.Present`). On Obsidian that is one filtered script, not one per `ListBatchSize` notes.

### Submit

`submit`: the caller names an item, a trigger (or the engine picks the single forward move) and an output.

```mermaid
flowchart LR
    V["1 Validate"] --> P["2 Plan<br/>in memory"] --> E["3 Execute<br/>plan log, writes"] --> A["4 after commands"]
```

1. Validate: the action exists for the item's type and state; the role may fire it; guards (`if`) hold; the output matches the action's schema. Any miss refuses the submit with every reason.
2. Plan: `Planner` plays the whole cascade in memory over an `OverlayStore`: the move, its `do` steps, effects, `child-settled` and other events it raises.
   - Steps count against `cascade.max-steps` (`cascade-limit`).
   - Every written field is checked against its part (`PartSet.Check`: `undeclared-part`, `invalid-part`).
   - Type constraints (`holds`, part keywords) are checked against the post-state of every touched item.
   - Any violation means nothing is written.
3. Execute:
   - The read set and every step's base token are verified in one `IItemTokenReader.Tokens` call (a store without it: one `Get` per id). A missing or changed item is `plan-stale`; nothing is written.
   - The plan goes to the plan log (`IPlanLog`).
   - `RollForwardExecutor` applies the writes with token-checked puts, the moved item last, then closes the log.
   - A stale token is `stale-token`, retried by `RetryingEngine`.
4. `after` commands run once the plan has committed. A failure is reported in `unfired`.
   - A step with `fire: <trigger>` whose command prints a JSON object gives a follow-up event (`AfterFire.Follow`): a `submit` of that trigger on the same item, as role `system`. `EffectsExecutor` returns it in `ExecResult.FollowUps`; `PlanningEngine` submits each as its own run once the commit is done. A refused follow-up is an after failure and the committed move stays.

`submit(..., dryRun: true)` runs steps 1 and 2 only and returns the preview.

Crash recovery:

- A crash leaves an Open log. It blocks every item it covers (`plan-pending`) until an operator recovers it through `IPlanRecoveryFlow` (`list_pending_plans`, `resume_plans`, `resolve_plan`, over `PlanningEngine`): roll forward, or `RollbackExecutor` for a plan that cannot finish.
- `Pending` reports each plan's liveness (lease owner = plan id, unexpired). A live plan is refused `plan-live` and never undone.
- Discard runs under the plan lease, like Resume.

### Request memo

`ToolCalls.InvokeAsync` opens a `RequestMemo` for each tool call (MCP and `aw` verbs). `ResilientStore` routes reads through it, outside its retry.

- The first unfiltered `Find` lists the store once. Later Finds and `Get`s of a listed id answer from that listing. A filtered `Find` before any listing asks the store, and a repeat of the same filter answers from memory.
- A `Get` of an id the memo lacks asks the store, so a rival's create is seen. `Tokens` always asks the store.
- Writes update the memo. A refused or throwing write, a refused lease, or a `Tokens` read that disagrees with a held token clears it.
- The memo ends with the call. `OverlayStore` still lists unfiltered and filters after merging its own writes.

### Call telemetry

`ToolCalls.InvokeAsync` (and `FlowCallRecorder` for `aw improve`) opens a live `aw.tool_call` span with `CallTelemetry.BeginCall` and makes the call context ambient (`AsyncLocal`): workflow, item, type, state, role, trigger, tool, host.

Everything inside the call reaches the one facade, `CallTelemetry`, through seams wired at composition. No store and nothing in Core names a telemetry library (`StoreTelemetryFitnessTests`).

| Seam | Where |
|---|---|
| Engine steps | Core opens `IStepTracer.Begin(EngineSteps.X)` around guards, lease expiry, derived labels, pending plans, planning and commit |
| Store calls | `EngineComposition` wraps the store as `ResilientStore(TracedStore(store))` and the plan log as `TracedPlanLog`; timing sits inside the retry and the request memo |
| Backend calls | `StoreModules` wraps the Obsidian CLI runner in `TracedObsidianRunner`; `ObsidianCliRunner.OnGateWait` reports the `ObsidianCliGate` wait |

Each step is a child span and a duration tagged with the context. A claim sets the item it picks (`IStepTracer.Focus`), so later steps and the call span carry it. While nothing listens, `Begin` returns null and the decorators allocate nothing (`UntracedAllocationTests`). Names live in `TelemetryNames`; the list is in [configuration](configuration.md).

### Create

`create_item`: `ItemCreation.Create(type, role, actor, output)`:

1. Makes a placeholder item (field `type`, state `@new`).
2. Allocates the id from the type's `root` rule and the store's `IIdCounter`, retrying a lost id race.
3. Fires the `create` event through the type's `@new/create` action, with the usual role check, guards and output validation.

- A create rolled back after planning gives its id back (`IIdCounter.Release`) unless another create has taken a later number since.
- A type without `create:` is `not-creatable`.

## Engine model

- One engine. An item is an id, a state, fields and facets. Every change is an event routed to an action: `from` state, `on` event, `roles`, guards (`if`), and `before`/`do`/`after` command calls.
- Commands are the only extension point. A reads command is a predicate. A writes command appends write ops (`SetState`, `SetField`, `EmitEvent`, `EmitTo`, `CreateItem`). The planner applies the ops atomically.
- The workflow YAML is a front end: `ProductYamlLoader` lowers it to actions. An item's `type` field selects the actions that apply (`type:name`).
- Parts are the item's declared fields. A store holds every part; the Obsidian store also lays them out in the note (`IPartPlacer`, [Store layout](#store-layout)).
- Terminal is derived: a state with no action whose `to` names a different state. Class words `terminal`, `non-terminal`, `satisfies-dependencies`, `satisfies-siblings` are reserved; a state cannot be named one.
- JsonLogic operators: `var`, `if`, `==`, `!=`, `===`, `!==`, `<`, `<=`, `>`, `>=`, `and`, `or`.
  - `==` is null-strict.
  - Strings order ordinal (`"10" < "9"`).
  - `var` takes `[path, default]`.

### Leases and assignee

A `to:` move changes the state and nothing else. Lease (`claimed-by`, `lease-expires`) and assignee are written as visible steps, by the author or by a named template.

- Steps: `lease-take(claimed-by, duration)`, `lease-release`, `assign(assignee)` (blank clears), `unassign`. Guards: `lease-free`, `lease-claimed-by`.
- `lease: true | PT2H` on an action is one-to-one with guard `lease-free` plus step `lease-take`.
- `as: {<role>: {lease: PT30M}}` lowers to a variant action for that role, placed before the base action.
- A self loop omits the release and keeps the lease. The generated `effect` handler never touches the target's lease.
- Load errors:
  - `lease-leak`: a claim state needs an action that leaves it and runs `lease-release`. An `on: lease-expired` action also satisfies it.
  - `missing-holder-guard`: a leaving action a claimer role can fire needs `lease-claimed-by` or `lease-free`.

### Links

- Root `links:` lists `{name, sources, targets, cardinality?, cycles?, inverse?, if?}`. One direction is stored (on the source); the inverse is derived by query.
- A link's `if:` is a list of `{command, inputs?, on?}`, appended at load to the guards of every matching action of the `sources` types. `on:` defaults to `[claim]` and stands for any action that takes a lease.
- Built-in `deps-satisfied` with `link: <kind>` holds when each target is in a state flagged `satisfies-dependencies`. `ancestors: true` also checks the parent chain.
- A false link guard refuses the action with `link-unsatisfied`. `claim_next` skips the item and `Available` omits the move.
- Cardinality, endpoint types and cycles are constraints on `links.<kind>`, enforced on every write.

Guard reads:

- Guards and commands read the items they name by id (`ItemLookup.Fetch`), so under the planning overlay only those enter the read set. A walk past `ItemReads.ListingThreshold` items lists the store once where `IItemIndex.ListingIsCheap`.
- A read that must tell an unreadable item from a missing one uses `IStateStore.Fetch`: `Ok(null)` is missing, a violation is that note's read error, and only `obsidian-unavailable` and `obsidian-no-output` are outages that throw. A guard or reader reports the read violation, never `not-found` or `plan-stale`.
- `GuardReadFitnessTests` pins the rule and lists the readers it covers.

### Return rule (`to: return`, `return-to`)

- `to: return` moves to the origin and clears `return-to`.
- The origin is the stored `return-to` field, else the source state of the last real entry in the transition log (self loops and returns do not count). Neither: `no-origin`.
- `return-to: <state>` on an entering action sets the field when the target state has a `to: return` action; elsewhere it is `invalid-value`.
- A move into a different state without `return-to` clears a stale value. A self loop neither sets nor clears.

### Event triggers (`on:`)

- `on: child-settled | lease-expired` (name or list) replaces the submit match, so the action cannot be submitted. It runs for system only and may not combine with `trigger`, other roles or `lease`.
- `lease-expired` is raised for an item whose lease is past due when the host scans (`Dispatcher.ExpireLeases`).
- `child-settled` is level-triggered. The engine sends it to:
  - the parent when a child changes state
  - the parent of every created child
  - an item entering a state with a listener
- Recursion is bounded by `cascade.max-steps` (`cascade-limit`).
- Child guard: `if: [{children: {type, all-in | any-in | none-in: <selector>, min: N}}]`. `min` defaults to 1 for `all-in`, so an empty set is not settled.

### Composition of actions

- `uses` composes: the action's `if` is ANDed after the template's, `do` and `effects` are appended after the template's, every other key replaces.
- `shared:` expands at load.
  - The `for` form (`moves`, `leaving`, `actions`) adds `if`/`do` to existing actions, filtered by `in`, `roles` and `except`.
  - The `actions` form defines whole actions in each selected state and merges into a root template of the same name.
  - `for` entries apply after `actions` entries.
  - Selecting a terminal state in `in` for an action that leaves it is `terminal-exit`.
- `iterations` guard: `fewer-than: N` lowers to `log-entered`, `at-least: N` to `log-reached`. Entries before the last entry into a `reset-on` state do not count.
- State selector: a name, a list of names and class words, a class word alone, or `{class: <word>}`. With several types the result is the union. An unknown class is `invalid-value`; an unknown state name is `unknown-state`.

### Effects

- `emit-effect(target, types?, states?, relation?, set?, record?)` evaluates `set`/`record` per target with roots `item`, `target`, `parent`, `children`, `siblings`, `output`, then emits `effect` to the target. `related` = items the source links to by `relation`, plus items linking to it.
- `fire: <trigger>` routes through the target's own `roles: system` action for that trigger (the loader emits a clone on event `effect-fire`). Load fails (`no-fire-route`) if a selected state lacks a route.
- Other keys go through the generated `effect` action running `apply-effect`:
  - `assignee`, `priority` and declared parts set fields.
  - `record` adds an activity. A re-fire adds nothing while an open record of that kind and ref stands.
  - `set: {status: ...}` is `invalid-value`.

### Derived

`derived: [{name, state?, when: [...]}]` under a type is a read-model label. It moves and writes nothing.

- Conditions: `{children, all-in | any-in | none-in, min}`, `{lease: held | free}`, `{activity, outcome?, unresolved?}`.
- Names come out in file order, once each. `held` means the expiry is ahead.
- `DerivedEvaluator.Names` evaluates; `get_item` fills `derived`.

### Cascade and path sets

- Root `cascade: {max-steps: N}` (integer >= 1, default 50) becomes `EngineOptions.MaxSteps`. The engine counts events per fire.
- Root `path-sets: {name: glob | [glob...]}`. Guards `scope-within` and `scope-outside` take one declared set. Within needs a non-empty scope whose every glob matches the set. Outside is its exact negation, so an empty scope is outside.
- `output.resolves` entries: a kind, `{kind, cite: each}` or a list.
  - A bare kind resolves all open records of the kind.
  - A cited kind needs `output.resolved`, a list of refs naming every open record of the kind and nothing else.
  - Nothing resolves on a refusal.

### Part constraints

- A constraint is `{facet, predicate, arg, code, message, in?}`.
- Predicates: `holds`, `min`, `max`, `unique`. Link kinds add `sources`, `targets`, `acyclic`.
  - `holds` is a JSON Schema over the item's parts, evaluated by the same validator as output schemas. A regex past its time limit is `pattern-timeout`.
  - `unique`: `true` within the item, `items` across items of the type.
- One checker (`Constraints.Check`), three evaluation points:

| Point | When |
|---|---|
| Write | The planner checks the post-state of every touched item |
| Review | `review-valid` on the covered part |
| Transition | A `holds` guard lowers to `part-holds` |

- Declared per type: `holds: [{schema, in?, code?, message?}]`.
- Declared per part: `aw-key`/`aw-unique` (unique within the item), `aw-unique-across: type`, `aw-message` (message per keyword).
- The first failing keyword picks the default code:

| Keyword | Code |
|---|---|
| too few | `too-few-<part>` |
| too many | `too-many-<part>` |
| missing | `missing-<part>` |
| pattern | `<part>-pattern` |
| not allowed | `<part>-not-allowed` |
| not unique | `<part>-not-unique` |
| other | `invalid-part` |
| links | `too-many-links-<kind>`, `link-source-type`, `link-target-type`, `link-cycle` |

- An unanchored `pattern` is a load warning (`pattern-unanchored`).
- Part commands (`part-has`, `part-add`, `part-set`) take the part by name. The loader adds what its declaration says (section heading, mint, key, file-scope globs), so Core names no part.
- Link rules come from root `links:` and are generated for every type at load. The cycle walk is bounded at 1000 items.

### Part display and in-place edit

- `PartDisplay.Of(part)` reads how a part shows as text from its schema, store-neutral:

| Display | Schema shape |
|---|---|
| `Section` | A string with `contentMediaType: text/markdown`, or `aw-render: {as: section}` |
| `List` | An array of objects with `aw-key` and one other string property, or `as: list`. One line per entry by the `aw-render.line` template, default `{<key>}: {<other>}` |
| `Inline` | Anything else |

- The heading is `aw-render.heading`, else `title`, else the part name. Hints: [workflow reference](workflow-reference.md).
- A hint the shape cannot honour, or two body parts under one heading, is `part-unplaceable` (load error). `PartLine` renders and parses one entry; text that does not match is `malformed-note`.
- A store that lays parts out takes `PartLayout` through `IPartPlacer.Place` at startup and returns author warnings.
- Obsidian: sections and list bullets in the note body, other parts in frontmatter, a part in both is `malformed-note`. Placement rules: `ObsidianLayout` (`src/AgentWorkflow.Stores/Obsidian`); the note format is under [Obsidian store](#obsidian-store).
- Links (`ObsidianNoteCodec`): a frontmatter value wholly `[[id]]` (also `[[id|alias]]`, `[[id#heading]]`) reads as the plain id; `parent` is always written as `[[id]]`. The engine sees plain ids only.

Move schemas:

- A move schema lowers to `output-valid` on the effective schema plus `write-parts` for the bound properties. A property named after a declared part writes it with mode `replace`; `bind:` sets an alias, another `aw-edit` mode (`set`, `concat`, `union`, `upsert-by`) or `null` (move data). Link parts write `links`.
- A mint bind also raises the system field `minted` (`{part: highest n ever held}`). `aw-mint` numbers fresh entries above every id in use or ever minted, so ids dropped by a redraft are never reissued. A strict `replace-by` restores a removed id at or below that mark and refuses a higher one (`unknown-id`).
- Bad values are `invalid-edit`. An upsert with `existing: true` of a missing key is `unknown-id`.

## Conventions

- Commits `<type>(<work-item-id>)`, TDD with tests mirroring `src` paths, comments for non-obvious why only.
- Never `PUT /vault/`: Obsidian writes are token-checked, creates are temp + move (`StoreWriteFitnessTests`).
- `Outcome<T>`/`Violation` for expected failures, exceptions for faults. Every `Regex` has a match timeout.

## Run loop (`aw run`)

- `Cli/Orchestration/` holds the pure loop (`Options`, `Policy`, `Scheduler`, `Prompt`) and the ports (`IAgentAdapter`, `IRunWork`, `IRunLog`, `IStopSignal`); it names no role, state, trigger or tool.
- Adapters live in `Cli/Agents`; `Cli/RunCommand.cs` and `Cli/Hosting/RunHost.cs` are the wiring. The agent's own server is the Mcp executable, started through `McpLaunch`.

Tests: `RunLoopFitnessTests` and `ItemScopeFitnessTests` pin the loop's ownership. `tests/AgentWorkflow.Tests/Integration/RunEndToEndTests.cs` drives `RunCommand` over the real host, a file store and real keys with pwsh stub agents; the real `claude` is never started. New run tests use `RunFixture` (`tests/AgentWorkflow.Tests/Cli/Run`); block only on the stub's own cancel, never on a sleep.

Agent credentials and trust boundary: `RunHost` resolves the passphrase once (`IPassphraseSource`), signs a `RunGrant` with `TokenAttenuation.MintRoot` and disposes the root key. `DelegatedRunCredentials` derives each agent credential with `TokenAttenuation.Narrow`: a child JWT narrowed to one role, actor and item, expiring no later than the grant. The agent's own server trusts only the root public key; `TokenChain` verifies the chain link by link (ES256 only, depth at most 4). Residual risk: [configuration: isolation](configuration.md#isolation).

Failures: `RunScheduler` turns any non-cancellation failure around an item read or agent run into a `FailedLaunch`. `EngineRunWork.ReleaseAsync` (best effort) returns refusal violations only while the actor holds a live lease; the scheduler records them as `RefusedRelease`, and `RunCommand.WriteSummary` prints both. `RunHostServerEnvTests` pins the environment `RunHost.SessionOptions` forwards to the agent's server.

## Open work

- Per-subagent MCP scoping unverified; one session per role.
