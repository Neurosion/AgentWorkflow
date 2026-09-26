# AgentWorkflow

Spec: `docs/work-items/AGENTWF-US-001.md`.

## Build

- `dotnet build`, `dotnet test` (xUnit v3 on Microsoft.Testing.Platform).
- Cloud sessions: SDK via `apt-get install dotnet-sdk-10.0`; `global.json` rolls forward.

## Layers

- Domain → nothing. Pure; no packages.
- Application → Domain.
- Infrastructure → Application, Domain. Adapters only.
- Mcp → Application; Infrastructure only for DI composition.
- Enforced by `tests/AgentWorkflow.Tests/Architecture/LayerDependencyTests.cs`.

## Rules

- No workflow state held here; work-item store is source of truth.
- Never `PUT /vault/`; writes are token-checked `PATCH`.
- Tests: xUnit v3, Shouldly, NSubstitute, AutoFixture.
