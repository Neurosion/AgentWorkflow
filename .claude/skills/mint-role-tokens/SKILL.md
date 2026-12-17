---
name: mint-role-tokens
description: For an orchestrator spawning role subagents - mint one AgentWorkflow token per role and hand each subagent only its own
---

You need a shell where `aw` can read the signing key. Minting is never an MCP tool.

1. Run `aw mint dev,qa --actor <run-id>` (the agent roles the plan needs). One role prints the bare token; several print role-to-token JSON. Each actor is `<run-id>-<role>`, so leases never collide across roles.
2. Spawn each subagent with its own token in its prompt, with the instruction to pass it as `token` on every AgentWorkflow call. Never put another role's token in a subagent prompt.
3. Keep the tokens in the orchestrator only; do not write them to a file or a commit.

Mint agent roles only; keep operator-role tokens (`aw mint human`) to the person. Agents have no mint tool, so a subagent cannot mint.

Caveat: `aw` reads the signing key (`~/.agentworkflow/keys/<project>.private.pem`), and agents run as the same OS user, so deny them that folder in host permissions (`Read(~/.agentworkflow/keys/**)`). A launcher that starts one server per subagent can pass its token as `Identity__Credential` instead (`aw mint <role> --format env` prints that line), so the subagent never sees it (docs: configuration, identity).
