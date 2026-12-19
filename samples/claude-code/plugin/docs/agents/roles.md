# Roles

Every role reads this first. A project role prompt adds to this file. Loop and tool rules: [workflow-loop.md](workflow-loop.md). Formats and Ready/Done: [definitions.md](definitions.md).

Your workflow declares the roles, item types, states, moves and output fields. Read them from the server; never assume a name.

## Before working

1. `get_item`. State final (finished or abandoned)? Stop.
2. Item ready ([definitions.md](definitions.md))? If not, raise it ([escalation](workflow-loop.md#escalation)) and stop.
3. Upstream artifact usable (complete, unambiguous, traceable)? If not, raise it, naming what fails, and stop. Never fix another role's output.
4. `get_context` `feedback` non-empty (a reviewer sent this stage back): address every finding, then resubmit. Resubmitting clears it.

## What your role may do

- Role comes from your token. `claim_next` returns only items your role may claim.
- Moves and their output: pass `include: ["moves"]` on `claim_next`, `submit` or `get_item`. A move's name is its `trigger`. Send only the keys its `requires.shape` allows.
- A move that is not permitted lists why in `blockers` (`get_item`).
- A side move (`side: true` in `moves`) leaves the state unchanged and does not return. It may still write the item: a text correction, a priority change, tasks filed under a running item. `get_item` lists the ones open to you ([glossary](../glossary.md)).
- A move refused `role-denied` is held by another role and would pass its guard for you. `no-action`: no move of that name is open to you in this state. Never use another role's token.
- `get_workflow` shows the whole definition to definition readers only; `view=creates` lists what you may create.
- A relation kind the workflow's `links:` does not declare is refused.
- Redrafting a list whose entries carry ids (acceptance criteria): send the whole list. Each kept entry is `{id, text}` and keeps its id; an id you removed earlier may be sent again and is restored; an entry without an id (plain string or `{text}`) is new and gets the next id, never one used before; an id the item never held is refused `unknown-id`; entries left out are dropped.

## Skills

- A role prompt may name a skill. Invoke it at the moment the prompt names. Not available in your tool: skip the line.
- Skill says "ask" or "discuss with your human partner": use the workflow's question move ([escalation](workflow-loop.md#escalation)). No chat questions.
- Skill and these docs conflict: these docs win.
