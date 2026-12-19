# Extending AgentWorkflow

Where to add a tool, command, part display, store, definition key or AI tool profile. Layer rules: [architecture.md](architecture.md).

## Where to add what

### Tool

1. Add a const to `ToolNames`.
2. Add a flow interface in `Application/Flows`, and its engine implementation (registered in `EngineWorld.Register`).
3. Add a `[ToolSet]` class with a `[Tool]` method in `Application/Tools/...` (`*Tools.cs`). `ToolCalls` in `Composition` runs it for the MCP server and the `aw` verbs.
4. Add the role rule in `EngineAccess`.
5. Add tests: `Mcp/Reading/ToolSurfaceTests` and the role surface.

### Command (a guard, step or value the engine can call)

- Implement `ICommandSource` (defined in `Core/Contracts`) in `Core/Commands`. `BuiltIns` is the smallest example.
  - A `Reads` command is a predicate.
  - A `Writes` command returns write ops the engine applies atomically.
- Add the source to `EngineWorld.Sources`. A YAML action then names it in `if:` or `do:`.
- Process commands need no code. Add them to the catalog YAML (`samples/commands.yaml`), which is the allowlist. An action names one in `before` or `after`. Examples: [command examples](command-examples.md).

### Effect operator

Add it to `JsonLogic` in `Core/Commands`. Evaluation is ours: `==` is null-strict and strings order ordinal. Test in `JsonLogicTests`.

### Part display

- `PartDisplay` in `Core/Contracts` decides how a part shows as text: section, list or inline, from its schema and `aw-render`.
- A store that lays parts out in its own format implements `IPartPlacer`. `EngineWorld` hands it the `PartLayout` before any read, and its warnings are logged at startup.

### Store

Implement these from `Core/Contracts`:

| Interface | Notes |
|---|---|
| `IStateStore` | Writes take the `long expectedToken` and fail with `stale-token` on a mismatch |
| `IItemIndex` | |
| `IItemCreator` | `Create` returns `item-exists` for a taken id |
| `IItemDeleter` | |
| `IItemRestorer` | |
| `IItemLeaser` | |
| `IIdCounter` | `Release` hands back a number only while it is the last one given |
| `IPartPlacer` | Only if the store lays parts out |
| `IItemTokenReader` | Optional. Batch token read for plan verify. Without it the executor does one `Get` per read |

Then:

- Add the store to `StoreModules`.
- Prove it with the shared contract suites in `AgentWorkflow.Core.Tests`: `StoreContract`, `IndexContract`, `ItemLeaserContract`, `IdCounterContract`, `StoreCapabilityContract`.
- Add a store test class in `AgentWorkflow.Stores.Tests`.
- The plan log is not a store member. `FilePlanLog` is created in `EngineComposition` (path `Engine:PlanLogPath`).

### Definition key

1. Parse it in `ProductYamlLoader`.
2. Lower it to actions, guards or constraints (`YamlCompiler`). Check names against the same tables the loader already uses (`FacetShapes`).
3. Show it in `get_workflow` via `EngineWorkflowReport`.
4. Document it in [workflow-reference.md](workflow-reference.md).

## Setup and client profiles

`setup` (`src/AgentWorkflow.Cli/SetupCommand.cs`) writes `.agentworkflow/local.env`, then per AI tool the MCP entry, agent instructions, skills and docs.

Each tool is one entry in `src/AgentWorkflow.Cli/clients.json` (embedded): config path and servers key, `env` mode (`file`: the entry holds only `--env-file`), instructions file (`importBlock` set: an `@` import, otherwise a marked block), skills and docs dirs, detect paths and next-step text.

- Support a new tool by adding an entry and a `SetupCommandTests` case. No code change.
- `--env-file` is read for every verb by `HostBuilders` in `src/AgentWorkflow.Composition`. It ranks above real env vars; only command-line options rank higher.

## Call log

`ToolCalls` in `Composition` records metadata only (never arguments, results or tokens) through `ICallLog` to `JsonlCallLog` in `Application/Telemetry`; `CallStats` rolls it up. Writes go through `Application/Files/SharedAppend`, so several processes can share `CallLog:Path`. Layers: [architecture.md](architecture.md). Tests: `JsonlCallLogTests`, `CallStatsTests`, `CallLoggingTests`.
