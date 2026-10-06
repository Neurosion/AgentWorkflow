# AgentWorkflow

Spec: `docs/work-items/AGENTWF-US-001.md`. Docs: `README.md`, `docs/user-guide.md`, `docs/dev-guide.md`, `docs/agent-instructions.md`. Status: `docs/checkpoints/CHECKPOINT.md`.

## Build

- `dotnet build`, `dotnet test` (xUnit v3 on Microsoft.Testing.Platform). `net10.0`, warnings are errors.
- Cloud sessions: SDK via `apt-get install dotnet-sdk-10.0`; `global.json` rolls forward.

## Layers

- Domain → nothing. Pure; no packages.
- Application → Domain.
- Infrastructure → Application, Domain. Adapters only.
- Mcp → Application; Infrastructure only in `Program.cs` + `Composition/`.
- Enforced by `tests/AgentWorkflow.Tests/Architecture/` (layers, composition root, process neutrality, store writes, cert pinning).

## Rules

- No workflow state held here; work-item store is source of truth.
- Process as data: Domain/Application name no sample type, state, trigger or role.
- Never `PUT /vault/`; writes are token-checked `PATCH`; creates are temp POST + MOVE.
- Expected failures are `Outcome<T>`/`Violation`, not exceptions. Sole exception: MCP tool methods `OrThrow()` so the SDK infers `outputSchema` from `T`; the `Contained` filter maps it back to a violation result.
- Commands: catalog YAML (`Commands:Path`) is the allowlist; no shell, inputs full-match regex, child env allowlisted.
- Tests: xUnit v3, Shouldly, NSubstitute, AutoFixture; `FakeVault` for the store.

## Agents

- Every agent (orchestrator and subagents) runs caveman ultra in chat and reports; spawn prompts say so. Rule lives in `.agents/shared.md`.
