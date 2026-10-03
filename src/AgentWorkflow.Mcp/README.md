# AgentWorkflow.Mcp

Stdio MCP host: enforces a YAML-defined kanban workflow over work items stored as Obsidian notes. One server process serves every persona; each call carries its own identity token (`token` argument), decoded and verified per call. Tool surface and composition only; logic lives in `AgentWorkflow.Application`.

```
Workflows__default__Path=/abs/samples/kanban.basic.workflow.yaml Obsidian__ApiKey=... Session__TokenSecret=... \
  dotnet run --project src/AgentWorkflow.Mcp
```

Mint a token per persona:

```
dotnet run --project src/AgentWorkflow.Mcp -- mint-token --workflow default --role dev --actor dev-1
```

- `hook pre-tool-use --role <r> --actor <a>`: Claude Code PreToolUse file-scope check (exit 2 = block) — a separate, CLI-arg-identified path, unaffected by tokens.
- `hook post-tool-use [--threshold n] [--state-dir d]`: Claude Code PostToolUse nudge when a Bash command repeats within a session (exit 2 = feed stderr to the agent; fails open).
- Tools per call are derived from the token's role; missing/invalid token, bad role, or invalid workflow definition for that id → the call fails (`internal-error`/`role-denied`), not server startup.
- `Workflows:` registry (at least one entry, non-blank `Path`) is still validated eagerly at startup.
- Settings, client wiring, tools: `docs/user-guide.md`. Agent loop: `docs/agent-instructions.md`.
