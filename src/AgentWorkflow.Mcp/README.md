# AgentWorkflow.Mcp

Stdio MCP host: enforces a YAML-defined kanban workflow over work items stored as Obsidian notes. One server process = one role + one actor. Tool surface and composition only; logic lives in `AgentWorkflow.Application`.

```
Workflow__Path=/abs/samples/kanban.basic.workflow.yaml Obsidian__ApiKey=... \
  dotnet run --project src/AgentWorkflow.Mcp -- --role dev --actor dev-1
```

- `hook pre-tool-use --role <r> --actor <a>`: Claude Code PreToolUse file-scope check (exit 2 = block).
- Tools per role are derived from the definition; unknown role, `rollup`, bad actor or invalid definition → exit 1.
- Settings, client wiring, tools: `docs/user-guide.md`. Agent loop: `docs/agent-instructions.md`.
