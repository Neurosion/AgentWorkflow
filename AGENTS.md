<!-- agentworkflow:begin -->
## Workflow (AgentWorkflow MCP)

Work items live in the AgentWorkflow server; its tools are the only way to read or change them. Before the first claim, read [workflow-loop.md](docs/agents/workflow-loop.md) and [roles.md](docs/agents/roles.md). Open the other guides when their topic applies. Every call passes your `token` when the server's tools list that argument.

| Topic | Guide |
|---|---|
| Claim, submit, errors, filing items, identity | [docs/agents/workflow-loop.md](docs/agents/workflow-loop.md) |
| Roles, claims per role, skills | [docs/agents/roles.md](docs/agents/roles.md) |
| Review, acceptance criteria, bounce policy | [docs/agents/review.md](docs/agents/review.md) |
| Shell, worktrees, file scope | [docs/agents/shell-and-scope.md](docs/agents/shell-and-scope.md) |
| Output format, context budget, code navigation, self-check | [docs/agents/output-and-context.md](docs/agents/output-and-context.md) |
| Definition of Ready/Done, artifact formats | [docs/agents/definitions.md](docs/agents/definitions.md) |
<!-- agentworkflow:end -->

## Repo notes (not part of the block)

Setup installs the block above. This repo's `CLAUDE.md` imports this file.

This repo's own style, code navigation and scratch rules (not shipped): [.agents/repo-style.md](.agents/repo-style.md). Every agent follows them with the guides above.

This repo's own workflow (not shipped): before the first claim, also read [.agents/repo-workflow.md](.agents/repo-workflow.md) (claims and moves per role, worktrees, landing, review); Ready, Done and artifact formats are in [.agents/repo-definitions.md](.agents/repo-definitions.md).

MCP build copy list (agent-facing files; the build copies them, not this file):

- `docs/agent-block.md`, `docs/agent-instructions.md`, `docs/glossary.md`, `docs/getting-started.md`, `docs/build-a-workflow.md`, `docs/user-guide.md`, `docs/configuration.md`, `docs/tool-reference.md`, `docs/workflow-reference.md` (the `AgentDocs` item in `src/AgentWorkflow.Cli/AgentWorkflow.Cli.csproj`).
- `docs/agents/*.md`: all six topic guides (the `AgentGuides` item). `setup` writes them to `<client docs dir>/docs/agents/` and rewrites the block's `docs/agents/` links to match.
- `.agents/*.md`: not shipped; they are this repo's role prompts and rules for the sample workflow, so the block has no role-prompt row. A project writes its own role prompt file and maps it with `Run:Roles:<role>:Prompt:TemplateFile` ([configuration](docs/configuration.md)).
