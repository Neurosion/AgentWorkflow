---
name: author-workflow
description: Design or change an AgentWorkflow workflow YAML for the user's real process - interview, move table, draft, validate, confirm. Use when asked to create, edit or review a workflow definition.
---

Read `.claude/agentworkflow/docs/build-a-workflow.md` first. Follow it. Do not copy a sample as the base. Stay in the main thread, no subagents. Never read the whole schema or workflow reference: grep the one key you need. One interview round. Be terse.

1. Interview the user about their process: types, states, who moves items, what each move needs and produces. Use their words.
2. Write the move table (type, from, action, role, to, guard, output). Get the user's agreement before any YAML.
3. Draft the YAML from the model. Add only keys the table needs. Look up a key's syntax in `.claude/agentworkflow/docs/workflow-reference.md`, not by copying a whole sample.
4. Validate until `OK`:
   `aw validate-workflow --file <path> [--commands <catalog>]`
5. Show the diagram (`get_workflow(view=diagram)`) and confirm the shape with the user.
6. Dry-run a happy path and a refused path on a scratch store before saying it works.
