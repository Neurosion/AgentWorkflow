---
name: design
description: Turn an idea into one well-formed AgentWorkflow work item - short interview, read the creatable types, one create_item call. Use when asked to file, add or design a work item from an idea.
---

Stay in the main thread, no subagents. Never read the whole schema or workflow reference: grep the one key you need. Be terse. Name no type, state or role from memory; take them from the server.

1. Interview the user once, all questions in one message: goal, why, acceptance criteria, scope (files or folders), dependencies, parent item. Skip what the idea already answers.
2. Call `get_workflow(view=creates)`. Pick the type that fits; note its roles, required `output` fields and the section each fills. The view lists no `scope` field even when the type takes one. Scope is set at create when the type has `file-scope: <part>` and its `create.do` runs `part-set` on that part from `$output.scope` (`.agents/agentworkflow/docs/workflow-reference.md`, "Scope at creation"). If your role can read `get_workflow()`, its type index shows `fileScope` per type; true means send `scope`. If your role may create no type, stop and say so.
3. Map the interview onto the schema fields. Ask only for required fields still missing. Put acceptance criteria and dependencies in the fields or sections that take them; a parent that is not a field is not set here, say so. `scope` is a list of globs; each is tested as a literal path, so name extensions as well as folders. Send it only on a `fileScope` type, or when a refusal names `$output.scope`.
4. Make one `create_item(type, output)` call. A refusal writes nothing: fix from the violation (`unresolved-input` names a missing `$output.<key>`, `schema-invalid` a bad field), ask the user for any value you lack, then call again. Never guess a field.
5. Show the result (`id`, `type`, `state`) and the fields you filled. Stop.
