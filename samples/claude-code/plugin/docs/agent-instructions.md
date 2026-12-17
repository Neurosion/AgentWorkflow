# Agent instructions

AI agents via AgentWorkflow MCP server. Setup: [user-guide.md](user-guide.md).

Agent rules are split by topic in [docs/agents/](agents/). The index an agent loads first is the [agent block](agent-block.md) (setup installs it). Tools: [tool reference](tool-reference.md).

To brief an agent by hand, paste the agent block into its instructions and add one line with its own token: `Your AgentWorkflow token: <token>` (`configure-role` writes it). Connection identity (`Identity__Credential`, tools list no `token`) needs no token line.
