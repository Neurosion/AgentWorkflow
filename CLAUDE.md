# AgentWorkflow

Docs: `README.md`, `docs/user-guide.md`, `docs/dev-setup.md` (build, test, setup), `docs/architecture.md`. Agent rules: `AGENTS.md`.

## Build

- `dotnet build`, `dotnet test` (xUnit v3 on Microsoft.Testing.Platform). `net10.0`, warnings are errors.
- Setup, cloud-session SDK and local pack: `docs/dev-setup.md`.

## Layers

- Core → nothing. Contracts, engine, commands, loader.
- Stores → Core. File and Obsidian adapters only.
- Application → Core. Use cases, contracts, shared helpers.
- Composition → Application, Stores, Core. Config, store, engine, telemetry wiring; only project naming Stores.
- Mcp → Application, Composition, Core. MCP tools, filters, stdio server. Never references Cli.
- Cli → Application, Composition, Core. The `aw` command: run loop, agents, dashboard, setup, hooks, tool verbs. Never references Mcp; starts the server through `McpLaunch`.
- Enforced by `tests/AgentWorkflow.Tests/Architecture/` (layers, composition root, process neutrality, store writes, cert pinning).

## Rules

- No workflow state held here; work-item store is source of truth.
- Process as data: no src project names a sample type, state, trigger or role.
- Never `PUT /vault/`; writes are token-checked `PATCH`; creates are temp POST + MOVE.
- Expected failures are `Outcome<T>`/`Violation`, not exceptions. MCP tool methods return `ToolResults.From(outcome)`: one `TextContent` JSON block, a violation becomes an `isError` result. No `structuredContent`, no `outputSchema`; the `Contained` filter turns stray exceptions into `internal-error`.
- Commands: catalog YAML (`Commands:Path`) is the allowlist; no shell, inputs full-match regex, child env allowlisted.
- Tests: xUnit v3, Shouldly, NSubstitute, AutoFixture; `FakeVault` for the store.

## Repo rules

Style, code navigation and scratch rules of this repo:

@.agents/repo-style.md

@AGENTS.md
