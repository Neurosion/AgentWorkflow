---
name: configure-role
description: Guided setup of role-level access to an AgentWorkflow MCP server
---

1. Retrieve a list of available roles from the Agent Workflow MCP using `get_roles`

2. Retrieve a list of available agent personas from the user's Claude settings or local configuration

3. Ask the user which persona+role combinations they want configured. Guide them through this process simply.

4. Per combination, mint a new access token and store it in the persona's configuration file with instructions to pass it to every AgentWorkflow tool call. If unable to store automatically: hand token to user and instruct them to add it to their agent's instructions (a `CLAUDE.md`, a system prompt, or similar) so it is sent as the `token` argument on every tool call. Nothing forwards it automatically; skipping this means every call gets rejected for no token.


To mint a token (needs `Session__TokenSecret` set in the shell, the same value the server uses):
```sh
dotnet dnx AgentWorkflow.Mcp --prerelease --yes -- mint-token --workflow <workflow-id> --role <role> --actor <actor>
```

Where:
- `<workflow-id>` is the configured workflow ID (from `WORKFLOW_PATH` env var)
- `<role>` is the role being configured (from `get_roles` result)
- `<actor>` is the persona name (alphanumeric, underscore, dash; max 63 chars)