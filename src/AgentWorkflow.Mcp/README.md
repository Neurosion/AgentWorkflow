# AgentWorkflow.Mcp

Stdio MCP server: enforces a YAML-defined workflow over work items stored in a folder of files or an Obsidian vault. Argument mode: one server process serves every agent; each call carries its own identity token (`token` argument), verified per call. Connection mode (`Identity__Credential` set): one server per agent, identity from that credential, no `token` argument. Tool surface and composition only; logic lives in `AgentWorkflow.Core` and `AgentWorkflow.Application`. The `aw` command (`AgentWorkflow.Cli`) runs, sets up and inspects a workflow and starts this server when it needs one.

```
Workflows__default__Path=/abs/samples/getting-started.workflow.yaml Store__Kind=file Store__File__Root=/abs/items Session__PublicKeyPath=/abs/keys/my-project.public.pem \
  dotnet run --project src/AgentWorkflow.Mcp
# or: dotnet run --project src/AgentWorkflow.Mcp -- --env-file /abs/.agentworkflow/local.env
```

- `--env-file <path>`: `KEY=VALUE` settings file; overrides real env vars for every key it defines.
- `--Server:Profile operator`: serve the operator tools instead of the agent tools.
- Tools per call are derived from the token's role; missing/invalid token, bad role, or invalid workflow definition for that id → the call fails (`internal-error`/`role-denied`), not server startup.
- `Workflows:` registry (at least one entry, non-blank `Path`) is still validated eagerly at startup.
- Setup and client wiring: `docs/user-guide.md`. Settings: `docs/configuration.md`. Tools: `docs/tool-reference.md`. Workflow keys: `docs/workflow-reference.md`. Agent loop: `docs/agent-instructions.md`.
