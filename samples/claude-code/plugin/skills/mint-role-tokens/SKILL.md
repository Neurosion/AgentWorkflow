---
name: mint-role-tokens
description: For an orchestrator spawning role subagents - mint one AgentWorkflow token per role and hand each subagent only its own
---

1. List the roles to run (`get_roles`, or the ones the plan needs).
2. Mint them in one call; the output is a JSON object `role -> token`:
   ```sh
   dotnet dnx AgentWorkflow.Mcp --prerelease --yes -- mint-token --workflow <workflow-id> --roles dev,qa,code-reviewer --actor <run-id>
   ```
   Each token's actor is `<run-id>-<role>`, so leases never collide across roles.
3. Spawn each subagent with its own token in its prompt, with the instruction to pass it as `token` on every AgentWorkflow call. Never put another role's token, or `Session__TokenSecret`, in a subagent prompt.
4. Keep the JSON in the orchestrator only; do not write it to a file or a commit.

Caveat: this runs `mint-token` in the orchestrator's shell, so that shell holds the secret. Subagents that inherit the orchestrator's environment hold it too; run them with an environment that omits `Session__TokenSecret`.
