# Developer guide

Spec and history: `docs/work-items/AGENTWF-US-001.md` (Technical Direction). Operator view: [user-guide.md](user-guide.md).

## Architecture

- `net10.0`, `TreatWarningsAsErrors`, nullable, shared in `Directory.Build.props`; solution `AgentWorkflow.slnx` (5 projects).
- Stateless: every call reads the store; no workflow state in the process. Obsidian notes are the source of truth.
- Process-neutral: types, states, triggers, roles come from the YAML; code names none of the sample's.

| Layer | References | Holds |
|---|---|---|
| Domain | nothing (no packages) | Primitives, `WorkItem` aggregate, definition model + invariants, `WorkflowPolicy` (pure; takes `now`), persistence ports |
| Application | Domain | Use cases (one class per tool), `ItemContextLoader`, role → tools, command expansion (`TransitionCommands`), `WorktreeLayout`, ports `IWorkflowRuntime`, `IActorContext`; `TimeProvider` clock |
| Infrastructure | Application, Domain | Adapters: YAML loader + JSON Schema, command catalog + process runner, JsonLogic, Obsidian transport/reader/writer/id allocator, glob matcher |
| Mcp | Application; Infrastructure only in `Program.cs` + `Composition/` | Stdio host, tool classes, per-role filter, hook CLI verb |

```mermaid
graph TD
    Mcp["Mcp<br/>stdio host, tools, hook CLI"]
    Infra["Infrastructure<br/>Obsidian transport, YAML loader, JsonLogic"]
    App["Application<br/>use cases, RoleTools, ports"]
    Domain["Domain<br/>WorkItem, WorkflowPolicy, primitives"]

    Mcp --> App
    Mcp -. Composition/Program.cs only .-> Infra
    Infra --> App
    Infra --> Domain
    App --> Domain
```

Fitness tests (`tests/AgentWorkflow.Tests/Architecture/`):

- `LayerDependencyTests`: project references per the table.
- `CompositionRootTests`: Mcp touches Infrastructure only in the composition root; no global using.
- `ProcessNeutralityFitnessTests`: Domain has no package; Domain/Application name no sample process value.
- `StoreWriteFitnessTests`: no `PUT`; POST/MOVE/DELETE only in their allowed members.
- `CertificateValidationFitnessTests`: cert validation hooks only in `PinnedCertificateHandlerFactory`.
- `SolutionStructureTests`: exactly the five projects.

## Project map

```
src/AgentWorkflow.Domain/
  Primitives/      value objects, Outcome<T>, Violation, ViolationCode
  WorkItems/       WorkItem aggregate + records (activity, transition, finding, origin)
  Workflows/       WorkflowDefinition, types/states/transitions (compiled actions)/claims/gates/advances/effects, invariants
  Policy/          WorkflowPolicy, Readiness, Reconciliation, Rollups, OutputApplier, EffectPlanner, guards
  Persistence/     IReader/IWorkItemReader, IWriter, IChildIdAllocator, specifications, ProviderCapabilities
  FileScope/       FileScopePolicy, RepoPath, IGlobMatcher
src/AgentWorkflow.Application/
  Reading/ Reporting/ Enforcement/{Claiming,Submitting,Flags,Assignment}/ Commands/ Worktrees/ FileScope/ Ids/ Context/
  RoleTools.cs ToolNames.cs Session.cs
src/AgentWorkflow.Infrastructure/
  Workflows/       YAML → Domain (workflow.schema.json embedded), GuardResolver, JsonLogic compiler
  Commands/        catalog loader, CommandHost (availability), process runner
  Yaml/            YAML reader helpers
  Obsidian/        Transport (HTTP, pinning, temp notes), Reading, Writing, Ids, Legacy/Parsing
  FileScope/       GlobMatcher (Microsoft.Extensions.FileSystemGlobbing)
src/AgentWorkflow.Mcp/
  Program.cs  Composition/  Tools/  Cli/ (hook, mint-token verbs)  ToolAccess.cs  ToolResults.cs
tests/AgentWorkflow.Tests/   mirrors src; Architecture/, Integration/, Samples/
samples/                     kanban.{basic,reviewed,advanced,commands}.workflow.yaml, commands.yaml, schemas/, claude-code/
```

## Key flows

**Startup**: only options binding/validation runs eagerly (`Workflows:` registry shape, Obsidian/Hierarchy/token secret options) — any failure: exit 1, stderr; no host, no transport. No workflow definition loads and no session starts at this point: identity (role/actor/workflow id) resolves per call now, not once at process start.

**Definition load** (`YamlWorkflowDefinitionReader`): YAML → `YamlTree` (aliases rejected) → `DefinitionSchema.Check` against `workflow.schema.json` (shape only; fails fast with YAML paths) → `TreeDto` → `TreeCompiler` (expands role sets, `actions` templates/`uses`, the `all` state, per-role `as` and keyed guards into the flat `WorkflowDto`; nothing downstream knows the tree exists) → `StageSchemas` (compiles each `output.schema`, relative to the YAML) → `DefinitionMapper` (guard resolution, lease values, command availability via `ICommandCatalog`) → `WorkflowDefinition.Create` (Domain invariants). A file that fails any later check returns every violation found, not the first.

**Tool call**: `TokenFilters.DecodeForCall` reads the `token` tool-call argument, verifies it (`ITokenValidator`), and stashes a `RequestContext` in the call's DI scope; `ScopedWorkflowRuntime`/`ScopedActorContext` resolve the workflow definition (via `Workflows:<id>:Path`) and `Session.Start(role, actor)` from it, lazily, per call. `ToolAccess.Called` rejects tools not in `RoleTools.For(def, role)` (`role-denied`); `ToolArguments.Validated` (innermost filter) checks arguments against the tool's input schema before the tool runs: missing required or wrong-kind → `invalid-argument` (names the argument, what was received, the expected parameters). `TokenFilters.DecodeForCall` maps `InvalidTokenException` (reason `Missing`/`Malformed`/`Expired`/`Unrecognised`, thrown by `HmacTokenValidator`) → `invalid-token`. `ToolAccess.Contained` maps `StoreUnavailableException` → `store-unavailable`, a `JsonException` from SDK argument binding → `rejected`, anything else (including a missing/invalid definition for the token's workflow id) → `internal-error` with message `Unexpected failure: <exception message>` (call token redacted to `[token]`; stack trace only in the log via `LogToolFailed`). Filter order, outermost first: `Contained`, `DecodeForCall`, `Called`, `Validated`. Fitness tests pin each code to its single owner. Use case returns `Outcome<T>` → `ToolResults.From`.

`ListTools` has no per-call argument channel (`ListToolsRequestParams` carries only a cursor), so it lists every registered tool for any caller; role access is enforced only on `CallTool` by `ToolAccess.Called`.

**Read**: `ItemContextLoader` reads item, parent, children, ancestors (≤ `Hierarchy:MaxDepth`), dependencies; `WorkflowPolicy.Reconcile` → blocking/warnings.

**Claim** (`ClaimNext`): `CandidateScan` first sweeps expired leases (`ExpireLeases.SweepAsync`, only states that have a `lease: expired` system action), then queries `(type, claim state)` per claim the role holds → order (held, assigned, claim definition order, priority, natural id) → each candidate's claim action is submitted through `Submit` with the claim's trigger; the first `Submit` accepts and takes the lease. `Readiness` is checked as for any submit (claim guards, dependencies). A claim with no `to` is a self-loop; one that records no transition is not special-cased. One token-checked save of that item only. `ListReadyWork` shares `CandidateScan`.

**Submit** (`Submit`):

1. Parse output; reject blanks. Load context with a `TokenLedger` (records each read's token).
2. Reconcile blocking → fail. Choose trigger (explicit, `when` match, single forward move; claims, `ask`, `answer`, abandon moves never inferred).
3. `WorkflowPolicy.Evaluate` (role, lease, guards incl. the action's `output.schema`, gates) → `OutputApplier.Apply` (sections, activities, relations, children, review) → `before` commands (a failure rejects) → transition + lease release (unless `keep-lease`) → `Effects.PlanAsync` (evaluate every effect, then apply) → `CascadePlanner.PlanAsync`: the rest of the cascade in memory (effect-moved items fire their own effects; each parent whose advance now holds advances as `system`, with its effects), over one instance per item (`TokenLedger`). Each item changes state at most once (`cascade-cycle`); total steps ≤ the workflow's `cascade.max-steps` (`cascade-limit`). Any failure → all violations, nothing written. `dry_run` stops here and returns the steps. Cancel sweeps are plain effects: story `cancelled` and leaf `obsoleted` set children's `status` to a terminal state through a `roles: system` action, so the load-time `EffectInvariants.LiteralStatus` check requires every non-terminal state of every swept type to have such an exit (an `all`-level `[human, system]` action covers them). Planning is depth-first: the submitted item counts as a step, terminal states have no actions so parent advances never re-fire on a swept item, and `Landing` evaluates gates over committed children before effects, so a story gate cannot see its own sweep (the story `cancelled` has no child gate; `obsoleted` keeps one).
4. Write order: reserve child ids on the item (parent token t0 → t1) → create new children → updated children + effect targets (`OrderedWrites`: children, siblings, parent) → **item last** (commit marker; `status` is its last PATCH).
5. `after` commands run once the item is committed; a failure goes to `unfired`.
6. Advances: `CascadePlanner.PlanAdvancesAsync` re-reads the moved items' parents (so the later of two racing sibling commits sees both) and `Submit` saves each advance in order, targets before the parent. Not atomic: a failed write stops the remaining advances and comes back in `unfired`, and as `unfired-rollup` on read; the submit stays committed.
7. Partial failure: commit failed → `uncommitted-child` / `uncommitted-effect` naming what was written; reconcile marks orphans via the operation id (`origin.op`) the item never recorded.

```mermaid
sequenceDiagram
    participant UC as Submit use case
    participant Policy as WorkflowPolicy
    participant Writer as ObsidianWorkItemWriter
    participant Store as Obsidian

    UC->>UC: parse output, reject blanks
    UC->>Store: ItemContextLoader (item, parent, children, ancestors)
    UC->>Policy: Reconcile (blocking?)
    Policy-->>UC: fail fast, or continue
    UC->>Policy: Evaluate(role, lease, guards, gates)
    Policy-->>UC: OutputApplier.Apply result
    UC->>Writer: reserve child ids (parent token t0 -> t1)
    Writer->>Store: create new children
    Writer->>Store: write updated children + effect targets
    Writer->>Store: write item last (commit marker)
    UC->>Policy: CascadePlanner (re-read parents, plan advances)
    UC->>Writer: write each advance in order
    Writer-->>UC: unfired[] on a failed write
```

**Note creation** (`ObsidianClient`): POST whole note to `_agentworkflow/tmp/<utc-ticks>-<guid>.md` → MOVE (no overwrite) to `<NotesFolder>/<id>.md` (409 = exists) → nonce re-read. `TempNoteSweeper` deletes stale temp notes (`TempNoteMaxAge`, ≤ `TempSweepMaxDeletes` per interval), `DELETE ?permanent=true`.

**Id allocation** (`ObsidianChildIdAllocator`): parent frontmatter `next-child: {<suffix>: <n>}`, bumped by one token-checked PATCH; existing children bound the start. Id = `<parent>-<suffix><n>`. `ChildIdReservation` retries per `IdAllocation:*`; a submit reserves once with its read token. Flags reserve the same way.

**Writes**: one `PATCH` per touched field, carrying the note's version token (`PatchInstruction`); 412 → `precondition-failed`, no retry. PATCH doesn't return the version (F-9), so the writer re-reads it.

## Obsidian note layout

```markdown
---
type: task
parent: "[[AW-US-1]]"
status: backlog
title: "Add parser"
lease: {"owner":"dev-1","expires":"2026-09-26T10:00:00Z"}
priority: 2
assignee: dev
scope: ["src/Parser/**"]
origin: {"op":"...","stage":"defined"}
depends-on: ["[[AW-US-1-T1]]"]
activities: [...]
transitions: [...]
next-child: {"R":2}
---
# AW-US-1-T2

## Description

...
```

- File name = id. Frontmatter values are JSON (valid YAML). Keys: `NoteKeys`.
- Sections are `##` under the `#` id heading; agent text is escaped so it can't open a sibling heading (`SectionText`).
- Children found by `parent` link; `references` derived on read.
- No `type` key = legacy layout: parsed by `LegacyNoteParser`, `legacy-format` warning, writes refused.

## Link types

- Names come from the workflow `links:` catalog (`LinkTypeDefinition`); Domain and Application name none. `LinkRules` validates a submit against it; `Readiness` and `OutputApplier` read it.
- One direction is stored (on the source). `GetWorkItem` derives the inverse by `RelationTo` query. Only legacy notes holding both `depends-on` and `blocks` need the `RelationKind` constants, for read-time dedupe.
- Fitness: `LinkNeutralityFitnessTests` fails on any sample link or inverse name in a Domain/Application string literal, except `Primitives/RelationKind.cs`.

## Extending

- **Tool**: const in `ToolNames` → rule in `RoleTools.For` → use case in Application returning `Outcome<T>` (register in `ServerComposition`) → `[McpServerToolType]` class in `Mcp/Tools/...` (`.WithTools<T>()`) → tests (`Mcp/Reading/ToolSurfaceTests`, role surface).
- **Guard**: implement `IGuard` (`Name`, `Check(GuardContext)`, `ReadsOutput=false` if judged on the stored item) in Domain/Policy (or Infrastructure if it needs a package) → add to `GuardResolver.TryResolve`.
- **Effect operator**: add to `JsonLogicExpressionCompiler.Supported` (allowlist; evaluation is the JsonLogic library's) → `EffectLoadingTests`, `JsonLogicDifferentialTests`.
- **Store adapter**: implement `IWorkItemReader` (+ honest `ProviderCapabilities`: never narrow an unsupported spec), `IWriter<WorkItemId, WorkItem>` (token-checked; `null` token = create-if-absent), `IChildIdAllocator`; register in `ServerComposition` instead of `AddObsidianReader`. Mirror `WriterContractTests`.
- **Command**: catalog YAML only (`samples/commands.yaml`); no code. Schema `Infrastructure/Commands/commands.schema.json`, checks in `CommandSpecValidator`, availability in `CommandHost`, expansion in `Application/Commands/TransitionCommands`, process in `ProcessCommandRunner`. A workflow names it in an action's `before`/`after`.
- **Definition field**: `workflow.schema.json` → `TreeDto` / `TreeCompiler` → `WorkflowDto` → `DefinitionMapper` → Domain model + invariants → `get_workflow(full=true)` view (and, if it belongs in the default outline, `WorkflowOutlineView`).

## Testing

- `dotnet build`, `dotnet test` (xUnit v3 on Microsoft.Testing.Platform). Skipped tests: symlink tests need a privilege Windows CI doesn't grant; the casing test needs a case-insensitive FS.
- Shouldly assertions, NSubstitute fakes, AutoFixture (+ `AutoFixture.Xunit3`), `FakeTimeProvider`.
- `FakeVault` (`Infrastructure/Obsidian/Reading/`): in-memory Local REST API (search via JsonLogic, token-checked PATCH, POST/MOVE/DELETE, fault injection).
- `Integration/Pipeline.cs`: every role's MCP session + the hook verb over one `FakeVault`, production composition. `PipelineFlowTests` runs the sample end to end.
- `Mcp/Reading/StdioSmokeTests`: real process over stdio.
- `Infrastructure/Workflows/Sample*Tests`: sample YAML loads and its gates hold. `Samples/`: Claude Code samples stay consistent.
- Cloud sessions: `apt-get install dotnet-sdk-10.0`; `global.json` rolls forward.

## Conventions

- Commits: `<type>(<work-item-id>): <outcome>`; every commit carries the id.
- TDD; tests mirror `src` paths.
- Never `PUT /vault/`; writes are token-checked `PATCH`.
- `Outcome<T>`/`Violation` for expected failures; exceptions only for transport faults.
- Comments: non-obvious why only.

## Local pack

`scripts/pack-local.ps1` packs the tool into a local folder feed (`$env:AW_LOCAL_FEED`, else `~/.nuget-local`) with a unique `0.1.0-local.<timestamp>` version, building under a temp artifacts path so a running server never blocks it. Point a project `.mcp.json` at `dotnet dnx AgentWorkflow.Mcp --prerelease --add-source <feed> --yes`, then reconnect after each pack. A private NuGet feed works the same way: upload the `.nupkg` there and swap `--add-source` for that feed.

## Releasing the plugin

`AgentWorkflow.Mcp@<version>` is pinned by exact version (`dnx` resolves
an exact version, not a range) in every sample launch command. Bumping
`PackageVersion` in `AgentWorkflow.Mcp.csproj` does **not** propagate —
update these by hand on every release, same version string in all:

- `samples/claude-code/mcp.json`
- `samples/claude-code/settings.json`
- `samples/claude-code/plugin/.mcp.json`
- `docs/user-guide.md` (synced to `samples/claude-code/plugin/docs/` by
  `dotnet pack`, see `CopyDocsToPlugin` in the csproj — run pack after
  editing this file, not before)
- `samples/claude-code/plugin/.claude-plugin/plugin.json` (`version` —
  independent of `PackageVersion`; bump it whenever the plugin's own
  contents change, e.g. a new sample file, not only on server bumps)

## Open work

- T16: legacy-note migration (migrating decorator) + F-49; legacy notes stay read-only until then.
- `check-vault` live-check command (automate F-9 checks).
- Custom item fields (only `status`, `assignee`, `priority` are settable by effects).
- F-9: live plugin behaviour unverified (PATCH version, heading targets, MOVE semantics, permanent delete).
- F-10: per-subagent MCP scoping unverified; one session per role.
