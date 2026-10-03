---
name: act-as
description: Run one AgentWorkflow action as a chosen role, for the person at the keyboard (not for agents)
disable-model-invocation: true
argument-hint: <role> <action> <item>
---

Perform `$ARGUMENTS` (`<role> <action> <item>`) as that role, using the same AgentWorkflow tool its agent would call.

1. Token: reuse one you already minted this session for `<role>`; otherwise mint one:
   ```sh
   dotnet dnx AgentWorkflow.Mcp --prerelease --yes -- mint-token --workflow <workflow-id> --role <role> --actor <your-name>
   ```
   Needs `Session__TokenSecret` set in your shell: the CLI reads that name, not `SESSION_TOKEN_SECRET` (the name `.mcp.json` maps into it). Never print or store the token beyond this session.
2. Call the tool for `<action>` with that token as the `token` argument: `submit` (`trigger: <action>`) for a state action, `claim_next`, `raise_flag`, `assign` as named. An ask or answer is a `submit` with `trigger: ask` or `trigger: answer`. Pass `<item>` as the item id.
3. Report the result, or the violations verbatim. Do not retry under a different role.

This is a convenience for acting by hand, not a gate: the server still enforces the role's permissions on the call.
