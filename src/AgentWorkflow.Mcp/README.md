# AgentWorkflow.Mcp

Stdio MCP host. Tool surface only; logic in `AgentWorkflow.Application`.

Run locally:

```
dotnet run --project src/AgentWorkflow.Mcp
```

Client config (`.mcp.json`):

```json
{
  "mcpServers": {
    "agentworkflow": {
      "type": "stdio",
      "command": "dotnet",
      "args": ["run", "--project", "src/AgentWorkflow.Mcp"]
    }
  }
}
```
