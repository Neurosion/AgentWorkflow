---
name: configure-role
description: Guided setup of role-level access to an AgentWorkflow MCP server
---

1. Retrieve a list of available roles from the Agent Workflow MCP using `get_role_tools` (an operator-connection tool: a server launched with `Server:Profile=operator`; otherwise read the roles from the workflow file)

2. Retrieve a list of available agent personas from the user's AI tool settings or local configuration (agent or persona definition files)

3. Ask the user which persona+role combinations they want configured. Guide them through this process simply.

4. Per combination, mint a new access token and store only its token line (`Your AgentWorkflow token: <token>; pass it as `token` on every AgentWorkflow call.`) in the persona's configuration file. The shared loop instructions are already in the project's agent instructions (setup installs them: an `AGENTS.md` block, or `.claude/agentworkflow.md`); don't repeat them. If unable to store automatically: hand token to user and instruct them to add it to their agent's instructions (`AGENTS.md`, `CLAUDE.md`, a system prompt, or similar) so it is sent as the `token` argument on every tool call. Nothing forwards it automatically; skipping this means every call gets rejected for no token.


To mint a token (`--env-file` finds the private key next to the public key `setup` recorded; otherwise pass `--private-key <file>`):
```sh
aw mint-token --env-file .agentworkflow/local.env --workflow <workflow-id> --role <role> --actor <actor>
```

Where:
- `<workflow-id>` is the configured workflow ID: `<id>` in the `Workflows__<id>__Path` setting (`default` after setup)
- `<role>` is the role being configured (from `get_role_tools` result)
- `<actor>` is the persona name (alphanumeric, underscore, dash; max 63 chars)