# Glossary

One word per idea, used the same way in every page. The "In YAML or tools" cell shows how the idea appears in workflow YAML or a tool name. Do not use a word under Avoid for that row's idea.

| Word | Meaning | In YAML or tools | Avoid |
|---|---|---|---|
| Work item | One piece of work, such as a story, a task or a review. The file store keeps each work item as one JSON file; Obsidian keeps it as a note. Item for short. The `kanban` preset is the exception: it names its work item type `card`. | `types`, `get_item` | card, ticket |
| Type | A kind of work item, such as `story` or `task`. Each type has its own states and actions. | `types` | |
| Parent, child | A work item can sit under another, such as tasks under a story. | `parent`, `children` | sub-item |
| State | Where a work item is now, such as `open`, `in-review` or `done`. | `states`, `get_item`, `query_work_items` (`status` field) | column |
| Action | A move from one state to another, such as `approve`. Each action names the roles that may take it. | `actions`, `submit` | transition |
| Move | One action taken on one work item. Its history lists the moves made; tool replies list the ones open to you. | `moves`, `history` | |
| Workflow | The YAML file that lists your roles, types, states and actions. The server refuses any move it doesn't allow. | `*.workflow.yaml`, `get_workflow` | rulebook, process file |
| Role | A job, such as `dev`, `reviewer` or `human`. An action names the roles that may take it. | `roles`, `get_role_tools` | persona |
| Actor | One specific agent or person acting in a role, such as `dev-1`. Recorded in each work item's history. | `--actor` | |
| Agent | An AI assistant that works through the server. Each agent acts as one role and one actor. | | bot |
| Token | A signed pass that tells the server an agent's role and actor. Each agent gets its own: per call (`token` argument), or once per server as its credential (`Identity__Credential`). | `token`, `mint-token`, `Identity:Credential` | API key, password |
| Claim | An action that takes a work item to work on. | `claim`, `claim_next` | grab, pick up |
| Lease | The time-limited hold a claim gives. Only the holder can move the work item; others wait until it is released or expires. | `lease` | lock |
| Ready | A work item that a role could claim now: its dependencies are finished and no one holds it. | `query_work_items` (`ready=true`) | |
| Dependency | A work item that must finish before another may start or finish. | `depends-on` | prerequisite |
| Store | Where work items are kept: a folder of JSON files, or an Obsidian vault. | `Store__Kind` | database |
| Board | The summary of every work item by state, who holds what and recent moves. | `workflow_summary` | |
| Violation | The reason the server refused a move. A refused move lists every violation at once. | `violations` | error code |
| Decision | In the sample workflows: a work item that asks a human a question. The asking work item waits until it is answered. | `decision` type, `ask` | |
| Flag | In the sample workflows: a work item that reports a problem without stopping work. | `flag` type, `report-issue` | |
| MCP | Model Context Protocol: the standard way AI tools connect to outside tools. AgentWorkflow is an MCP server. | | |
| Trigger | The name of the action a `submit` fires. Pass it when more than one action could apply. | `trigger` argument of `submit`, `moves` | |
| Part | A named piece of a work item's content, such as `description` or `commit`. `get_item` returns the short ones; `get_context` reads the long ones. | `parts`, `get_context` | |
| Context | The parts of a work item and of its parent that a role may read at one state. | `context`, `get_context` | |
| Guard | A check under `if:` that an action must pass. A refused move names every guard that failed. | `if`, `lease-free` | |
| Operator | A role that may use the operator tools, which report on the whole store. | `operators`, `Server:Profile=operator`, `workflow_summary` | |
| Preset | A workflow file shipped with the tool, installed by `aw setup`: `kanban` or `default`. | `--preset`, `samples/default.workflow.yaml` | |
| Side move | A move that leaves the item's state unchanged and does not return. Tools mark every such move `side` in `moves`, whether or not the workflow file declares `side: true` (sample: `definition-revised` rewrites a story's text, `priority-set` sets priority, `scope-changed` adds tasks). The `side: true` keyword marks a declared side action: loading refuses `to`, `lease`, `return-to` and `do` on it and leaves it out of shared `for:` entries, link gates, the lease-leak check and the holder-guard check. Neither mark limits what the output writes. Every keyword action is flagged; not every flagged move declares the keyword. | `moves[].side`, `side: true` | |
| Definition reader | A role that may read the whole workflow definition with `get_workflow`. | `definition-readers`, `get_workflow` | |
