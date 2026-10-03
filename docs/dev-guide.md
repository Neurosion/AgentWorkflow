# Developer guide

Spec and history: `docs/work-items/AGENTWF-US-001.md` (Technical Direction). Operator view: [user-guide.md](user-guide.md).

## Architecture

- `net10.0`, `TreatWarningsAsErrors`, nullable, shared in `Directory.Build.props`; solution `AgentWorkflow.slnx` (5 projects).
- Stateless: every call reads the store; no workflow state in the process. Obsidian notes are the source of truth.
- Process-neutral: types, states, triggers, roles come from the YAML; code names none of the sample's.

| Layer | References | Holds |
|---|---|---|
| Domain | nothing (no packages) | Primitives, `WorkItem` aggregate, definition model + invariants, `WorkflowPolicy` (pure; takes `now`), persistence ports |
| Application | Domain | Use cases (one class per tool), `ItemContextLoader`, role → tools, ports `IWorkflowRuntime`, `IActorContext`; `TimeProvider` clock |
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
  WorkItems/       WorkItem aggregate + records (activity, decision, transition, finding)
  Workflows/       WorkflowDefinition, types/states/transitions/stages/gates/advances/effects, invariants
  Policy/          WorkflowPolicy, Readiness, Reconciliation, Rollups, OutputApplier, EffectPlanner, guards
  Persistence/     IReader/IWorkItemReader, IWriter, IChildIdAllocator, specifications, ProviderCapabilities
  FileScope/       FileScopePolicy, RepoPath, IGlobMatcher
src/AgentWorkflow.Application/
  Reading/ Reporting/ Enforcement/{Claiming,Submitting,Decisions,Flags,Assignment}/ FileScope/ Ids/ Context/
  RoleTools.cs ToolNames.cs Session.cs
src/AgentWorkflow.Infrastructure/
  Workflows/       YAML → DTO → Domain (workflow.schema.json embedded), GuardResolver, JsonLogic compiler
  Obsidian/        Transport (HTTP, pinning, temp notes), Reading, Writing, Ids, Legacy/Parsing
  FileScope/       GlobMatcher (Microsoft.Extensions.FileSystemGlobbing)
src/AgentWorkflow.Mcp/
  Program.cs  Composition/  Tools/  Cli/ (hook, mint-token verbs)  ToolAccess.cs  ToolResults.cs
tests/AgentWorkflow.Tests/   mirrors src; Architecture/, Integration/, Samples/
samples/                     kanban.basic.workflow.yaml, schemas/, claude-code/
```

## Key flows

**Startup**: only options binding/validation runs eagerly (`Workflows:` registry shape, Obsidian/Hierarchy/token secret options) — any failure: exit 1, stderr; no host, no transport. No workflow definition loads and no session starts at this point: identity (role/actor/workflow id) resolves per call now, not once at process start.

**Tool call**: `TokenFilters.DecodeForCall` reads the `token` tool-call argument, verifies it (`ITokenValidator`), and stashes a `RequestContext` in the call's DI scope; `ScopedWorkflowRuntime`/`ScopedActorContext` resolve the workflow definition (via `Workflows:<id>:Path`) and `Session.Start(role, actor)` from it, lazily, per call. `ToolAccess.Called` rejects tools not in `RoleTools.For(def, role)` (`role-denied`); `ToolAccess.Contained` maps `StoreUnavailableException` → `store-unavailable`, a `JsonException` from SDK argument binding (e.g. a malformed `DateTimeOffset` arg) → `rejected`, anything else (including a missing/bad token, or a missing/invalid definition for the token's workflow id) → `internal-error` (details only in the log). Use case returns `Outcome<T>` → `ToolResults.From`.

`ListTools` has no per-call argument channel (`ListToolsRequestParams` carries only a cursor), so it lists every registered tool for any caller; role access is enforced only on `CallTool` by `ToolAccess.Called`.

**Read**: `ItemContextLoader` reads item, parent, children, ancestors (≤ `Hierarchy:MaxDepth`), dependencies; `WorkflowPolicy.Reconcile` → blocking/warnings.

**Claim** (`ClaimNext`): query `(type, stage state)` per owned stage → order (held, assigned, stage order, priority, natural id) → first whose `claim` is accepted gets a lease. Each stage loads with a synthesized `claim` action (a self-loop for the stage role that takes the lease and records no transition); `ClaimNext` submits it through `Submit`, which checks `Readiness` for it. One token-checked save of that item only.

**Submit** (`Submit`):

1. Parse output; reject blanks. Load context with a `TokenLedger` (records each read's token).
2. Reconcile blocking → fail. Choose trigger (explicit, `when` match, single forward move).
3. `WorkflowPolicy.Evaluate` (role, lease, guards incl. the stage `output-schema`, gates) → `OutputApplier.Apply` (sections, activities, relations, children, review) → transition + lease release → `Effects.PlanAsync` (evaluate every effect, then apply) → `CascadePlanner.PlanAsync`: the rest of the cascade in memory (effect-moved items fire their own effects; each parent whose advance now holds advances as `system`, with its effects), over one instance per item (`TokenLedger`). Each item changes state at most once (`cascade-cycle`); total steps ≤ the workflow's `cascade.max-steps` (`cascade-limit`). Any failure → all violations, nothing written. `dry_run` stops here and returns the steps.
4. Write order: reserve child ids on the item (parent token t0 → t1) → create new children → updated children + effect targets (`OrderedWrites`: children, siblings, parent) → **item last** (commit marker; `status` is its last PATCH).
5. Advances: `CascadePlanner.PlanAdvancesAsync` re-reads the moved items' parents (so the later of two racing sibling commits sees both) and `Submit` saves each advance in order, targets before the parent. Not atomic: a failed write stops the remaining advances and comes back in `unfired`, and as `unfired-rollup` on read; the submit stays committed.
6. Partial failure: commit failed → `uncommitted-child` / `uncommitted-effect` naming what was written; reconcile marks orphans via the operation id (`origin.op`) the item never recorded.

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
decisions: [...]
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

## Extending

- **Tool**: const in `ToolNames` → rule in `RoleTools.For` → use case in Application returning `Outcome<T>` (register in `ServerComposition`) → `[McpServerToolType]` class in `Mcp/Tools/...` (`.WithTools<T>()`) → tests (`Mcp/Reading/ToolSurfaceTests`, role surface).
- **Guard**: implement `IGuard` (`Name`, `Check(GuardContext)`, `ReadsOutput=false` if judged on the stored item) in Domain/Policy (or Infrastructure if it needs a package) → add to `GuardResolver.TryResolve`.
- **Effect operator**: add to `JsonLogicExpressionCompiler.Supported` (allowlist; evaluation is the JsonLogic library's) → `EffectLoadingTests`, `JsonLogicDifferentialTests`.
- **Store adapter**: implement `IWorkItemReader` (+ honest `ProviderCapabilities`: never narrow an unsupported spec), `IWriter<WorkItemId, WorkItem>` (token-checked; `null` token = create-if-absent), `IChildIdAllocator`; register in `ServerComposition` instead of `AddObsidianReader`. Mirror `WriterContractTests`.
- **Command**: catalog YAML only (`samples/commands.yaml`); no code. Schema `Infrastructure/Commands/commands.schema.json`, checks in `CommandSpecValidator`, expansion in `Application/Commands/TransitionCommands`, process in `ProcessCommandRunner`.
- **Definition field**: `workflow.schema.json` → `WorkflowDto` → `DefinitionMapper` → Domain model + invariants → `get_workflow` view.

## Testing

- `dotnet build`, `dotnet test` (xUnit v3 on Microsoft.Testing.Platform). Current: 2908 tests, 8 skipped (symlink tests need a privilege Windows CI doesn't grant; casing test needs a case-insensitive FS).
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
- No tool returns an item's pending decision question.
- Submits from stage states need a lease, so human-only triggers there (sample: finding `wont-fix`, early story `cancelled`) can't be fired.
