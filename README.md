# AgentWorkflow

AgentWorkflow enforces the processes and requirements you define, enabling probabilistic work within deterministic guardrails.

- **Processes**: the states work moves through, the moves between them, and which of your roles may make each move.
- **Requirements**: checks a move must pass before it is accepted, such as:
  - commands that must succeed (a build, a test run, a linter)
  - output that must match a schema
  - conditions on related items (dependencies finished, sub-tasks complete)
- **Guardrails**
  - Focused context: each step gets only the parts you list for it
  - Work scope boundaries: limit work item changes with a file path allowlist
  - Leases: one holder per work item, for a set time
  - History: every move is recorded with who and when

[![linux](https://img.shields.io/github/check-runs/Neurosion/AgentWorkflow/main?nameFilter=build-and-test%20%28ubuntu-latest%29&label=linux)](https://github.com/Neurosion/AgentWorkflow/actions/workflows/ci.yml)
[![windows](https://img.shields.io/github/check-runs/Neurosion/AgentWorkflow/main?nameFilter=build-and-test%20%28windows-latest%29&label=windows)](https://github.com/Neurosion/AgentWorkflow/actions/workflows/ci.yml)
[![macos](https://img.shields.io/github/check-runs/Neurosion/AgentWorkflow/main?nameFilter=build-and-test%20%28macos-latest%29&label=macos)](https://github.com/Neurosion/AgentWorkflow/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/Neurosion/AgentWorkflow?include_prereleases)](https://github.com/Neurosion/AgentWorkflow/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

[![The readme workflow in the workflow viewer, stepping through backlog, ready, in-review and done with each state's moves](docs/images/readme-walkthrough.gif)](https://neurosion.github.io/AgentWorkflow/viewer/index.html?url=../workflows/readme.json)

The GIF shows the readme workflow, the one story workflow the examples below use. A story moves through these steps in order:

1. `backlog`: an analyst defines the story.
2. `ready`: a dev builds it.
3. `in-review`: a reviewer checks it.
4. `done`: the story is finished.

The viewer has three panels. The diagram shows the steps and the moves between them. The detail panel shows the selected step: who may act, and each move with its roles and rules. The configuration panel shows the workflow file, with the lines that define the selected step highlighted.

Explore this workflow yourself in the [workflow viewer](https://neurosion.github.io/AgentWorkflow/viewer/index.html?url=../workflows/readme.json).

- [The problem](#the-problem)
- [How it works](#how-it-works)
- [End-to-end work item walkthrough](#end-to-end-work-item-walkthrough)
- [Advanced: how this repo builds itself](#advanced-how-this-repo-builds-itself)
- [Other checks](#other-checks)
- [Quick start](#quick-start)
- [Example requests](#example-requests)
- [Key terms](#key-terms)
- [Documentation](#documentation)
- [Status](#status)
- [Contributing](#contributing)

## The problem

When several AI agents work on one project:

- Two agents start the same task.
- An agent says work is done when it is half finished.
- An agent reports that tests pass without running them.
- An agent invents facts, or writes poor code, and nobody checks before it merges.
- An agent skips a rule written in its prompt.
- Afterward, nobody can tell who did what, or when.

AgentWorkflow enforces your rules outside the agent, so every work-item move follows the same process.

## How it works

Agents work through AgentWorkflow's tools. Each claim and each submit passes through your workflow's checks.

```mermaid
sequenceDiagram
    participant A as Agent
    participant S as AgentWorkflow
    A->>S: claim a work item
    Note over S: checks the workflow: may this role claim it?
    S-->>A: lease (one owner, set time) and context (only the parts this step needs)
    Note over A: does the work
    A->>S: submit a move and its output
    Note over S: checks the workflow: role allowed, output matches the schema, tests and other commands pass
    alt every check passes
        S-->>A: move saved and recorded in history
    else a check fails
        S-->>A: refused with the reasons, nothing saved
    end
```

### Interfaces: MCP, CLI

- **Agents** use AgentWorkflow's [MCP](https://modelcontextprotocol.io) tools. Any MCP client can connect. `aw setup` configures Claude Code, Cursor and VS Code for you.
- **People and scripts** use the `aw` command line: setup, tokens, running agents, the dashboard and the same work-item actions the agents have.

## End-to-end work item walkthrough

The examples below use one work item, `STORY-1`, and the workflow in [samples/readme.workflow.yaml](samples/readme.workflow.yaml). An analyst defines the story, a dev builds it and a reviewer checks it. Replies are abridged.

| State | Claimed by | Moves out |
|---|---|---|
| `backlog` | analyst | `defined` to `ready` |
| `ready` | dev | `submitted` to `in-review` |
| `in-review` | reviewer | `approved` to `done`, `changes-requested` to `ready` |
| `done` | | |

Each section below covers one problem, in the order the story meets it.

| Problem | What stops it |
|---|---|
| Work comes back incomplete | [Output must match a schema](#1-output-must-match-a-schema) |
| An agent works from the wrong information | [Context limited to the current step](#2-context-limited-to-the-current-step) |
| Two agents start the same task | [Claims and leases](#3-claims-and-leases) |
| An agent reports tests that never ran | [Pre-move checks](#4-pre-move-checks) |
| An agent skips a rule in its prompt | [Role permissions](#5-role-permissions) |
| A reviewer skips an acceptance criterion | [Reviews cover every acceptance criterion](#6-reviews-cover-every-acceptance-criterion) |
| Nobody can tell who did what | [Move history](#7-move-history) |

The examples follow one style:

- JSON objects with 2 or more keys: one key per line. Objects with 0 or 1 key may stay inline.
- JSON arrays: inline only when every element is a plain scalar. Arrays of objects: one element per line.
- YAML maps: block style.
- YAML lists: inline only when every element is a plain scalar. Lists holding maps: block style.
- Elision: `# ...` and `...` mark lines left out.

---

### 1. Output must match a schema

Defining a story in `backlog` needs a description and at least one acceptance criterion. `output.schema` on the `defined` move names the schema the analyst's output must match. The server refuses an output missing either one and saves nothing.

The analyst creates the story and claims it.

The analyst calls `create_item`:

```json
{
  "type": "story",
  "output": { "title": "Lock accounts after failed logins" }
}
```

The server replies:

```json
{
  "id": "STORY-1",
  "type": "story",
  "state": "backlog"
}
```

The analyst calls `claim_next`:

```json
{}
```

The server replies:

```json
{
  "item": "STORY-1",
  "state": "backlog"
}
```

The workflow limits the `defined` move to the analyst and names an output schema:

```yaml
backlog:
  description: "The story waits for an analyst to define it."
  actions:
    # ...
    defined:
      description: "The analyst adds the description and criteria, and the story is ready."
      uses: leave
      roles: [analyst]
      to: ready
      output:
        schema: schemas/readme.story-defined.json
```

<details>
<summary>The schema, <code>schemas/readme.story-defined.json</code></summary>

```json
{
  "type": "object",
  "required": ["description", "criteria"],
  "properties": {
    "description": { "type": "string" },
    "criteria": {
      "type": "array",
      "minItems": 1,
      "items": { "type": "string" }
    }
  },
  "additionalProperties": false
}
```

</details>

The analyst forgets the criteria.

The analyst calls `submit`:

```json
{
  "item": "STORY-1",
  "trigger": "defined",
  "output": { "description": "Lock an account for 15 minutes after 5 failed logins." }
}
```

The server refuses:

```json
{
  "violations": [
    { "code": "schema-invalid" }
  ]
}
```

Nothing is saved. The analyst adds the criteria and submits again. The server stores them as `AC1` and `AC2`.

The analyst calls `submit`:

```json
{
  "item": "STORY-1",
  "trigger": "defined",
  "output": {
    "description": "Lock an account for 15 minutes after 5 failed logins.",
    "criteria": [
      "The 5th failed login locks the account.",
      "A locked account unlocks after 15 minutes."
    ]
  }
}
```

The server replies:

```json
{
  "item": "STORY-1",
  "state": "ready"
}
```

A field the schema does not list is refused too.

---

### 2. Context limited to the current step

The dev who claims a story in `ready` reads its description and acceptance criteria. `context.parts` on the `ready` state lists the parts the server sends with that claim, and it sends no other parts.

```yaml
ready:
  description: "The story is defined and waits for a dev."
  context:
    parts: [description, criteria]
```

The dev calls `claim_next`:

```json
{}
```

<details>
<summary>The server replies</summary>

```json
{
  "item": "STORY-1",
  "state": "ready",
  "context": {
    "parts": {
      "description": "Lock an account for 15 minutes after 5 failed logins.",
      "criteria": "AC1: The 5th failed login locks the account.\nAC2: A locked account unlocks after 15 minutes."
    }
  }
}
```

</details>

The claim reply carries what the step needs. Open review findings are added when the story comes back from review.

---

### 3. Claims and leases

Every claim, in any state and by any role, holds the work item for 2 hours. `lease: PT2H` on the `claim` action makes the server refuse every other agent's claim of that item. The refusal lasts until the lease expires or the holder releases it.

```yaml
actions:
  claim:
    description: "A person takes the story and holds it for 2 hours."
    lease: PT2H   # 2 hours, as an ISO 8601 duration
```

This dev is `dev-1`. It holds `STORY-1`. A second dev asks for work.

The dev-2 calls `claim_next`:

```json
{}
```

The server refuses:

```json
{
  "violations": [
    { "code": "no-ready-task" }
  ]
}
```

---

### 4. Pre-move checks

A dev in `ready` can send a story to review only after the lint, build and run-tests commands pass. `before: [lint, build, run-tests]` on the `submitted` move makes the server run those commands first. If one fails, the server refuses the move and saves nothing.

```yaml
ready:
  description: "The story is defined and waits for a dev."
  # ...
  actions:
    # ...
    submitted:
      description: "The dev hands the finished work to review once lint, build and tests pass."
      uses: leave
      roles: [dev]
      to: in-review
      before: [lint, build, run-tests]
```

The dev says the work is done. `run-tests` fails.

The dev calls `submit`:

```json
{
  "item": "STORY-1",
  "trigger": "submitted",
  "output": {}
}
```

The server refuses:

```json
{
  "violations": [
    { "code": "command-failed" }
  ]
}
```

Nothing is saved. The commands come from a catalog you control: [command examples](docs/command-examples.md). The dev fixes the tests and submits again.

The dev calls `submit`:

```json
{
  "item": "STORY-1",
  "trigger": "submitted",
  "output": {}
}
```

The server replies:

```json
{
  "item": "STORY-1",
  "state": "in-review"
}
```

---

### 5. Role permissions

Only a reviewer should be able to approve a work item in the `in-review` state. `roles: [reviewer]` on the `approved` move makes the server refuse that move from any other role.

```yaml
in-review:
  description: "The work is done and waits for a reviewer."
  # ...
  actions:
    # ...
    approved:
      description: "The reviewer accepts the work and the story is done."
      uses: leave       # only the lease holder can move it; the move frees the lease
      roles: [reviewer]
      to: done
```

The dev calls `submit`:

```json
{
  "item": "STORY-1",
  "trigger": "approved",
  "output": {
    "outcome": "clean",
    "met": ["AC1", "AC2"],
    "unmet": [],
    "findings": []
  }
}
```

The server refuses:

```json
{
  "violations": [
    {
      "code": "no-action",
      "message": "No action for 'submit' in state 'in-review'."
    }
  ]
}
```

Only the `reviewer` role has `approved`, so the dev has no such move here. Retrying gets the same refusal.

---

### 6. Reviews cover every acceptance criterion

In `in-review`, the reviewer must mark every acceptance criterion as met or unmet. `output.review.covers` makes the server refuse a review that skips a criterion. `when.outcome` on `approved` and `changes-requested` lets only a `clean` review reach `done`.

```yaml
in-review:
  description: "The work is done and waits for a reviewer."
  # ...
  output:
    schema: schemas/review-pending.json
    review:
      covers: criteria
      # ...
  actions:
    # ...
    approved:
      description: "The reviewer accepts the work and the story is done."
      uses: leave
      roles: [reviewer]
      to: done
      when:
        outcome: clean
    changes-requested:
      description: "The reviewer finds problems and sends the story back to ready."
      uses: leave
      roles: [reviewer]
      to: ready
      when:
        outcome: findings
```

The reviewer claims the story.

The reviewer calls `claim_next`:

```json
{}
```

The server replies:

```json
{
  "item": "STORY-1",
  "state": "in-review"
}
```

The reviewer skips `AC2`.

The reviewer calls `submit`:

```json
{
  "item": "STORY-1",
  "trigger": "approved",
  "output": {
    "outcome": "clean",
    "met": ["AC1"],
    "unmet": [],
    "findings": []
  }
}
```

The server refuses:

```json
{
  "violations": [
    { "code": "criteria-uncovered" }
  ]
}
```

The reviewer finds `AC2` unmet and sends the story back.

The reviewer calls `submit`:

```json
{
  "item": "STORY-1",
  "trigger": "changes-requested",
  "output": {
    "outcome": "findings",
    "met": ["AC1"],
    "unmet": ["AC2"],
    "unmet-reasons": { "AC2": "The lock never expires." },
    "findings": []
  }
}
```

The server replies:

```json
{
  "item": "STORY-1",
  "state": "ready"
}
```

The next dev's claim includes the finding.

The dev-2 calls `claim_next`:

```json
{}
```

<details>
<summary>The server replies</summary>

```json
{
  "item": "STORY-1",
  "state": "ready",
  "context": {
    "feedback": [
      {
        "outcome": "findings",
        "by": "reviewer",
        "findings": [
          {
            "title": "AC2",
            "text": "The lock never expires."
          }
        ]
      }
    ]
  }
}
```

</details>

The server checks that every criterion is accounted for; whether a `met` mark is true is the reviewer's call, so use a reviewer role separate from the builder.

---

### 7. Move history

Anyone calls `get_item`:

```json
{
  "item": "STORY-1",
  "include": ["history"]
}
```

<details>
<summary>The server replies</summary>

```json
{
  "id": "STORY-1",
  "history": [
    {
      "from": "backlog",
      "to": "backlog",
      "role": "analyst",
      "actor": "analyst-1",
      "at": "...",
      "trigger": "story:backlog/claim"
    },
    {
      "from": "backlog",
      "to": "ready",
      "role": "analyst",
      "actor": "analyst-1",
      "at": "...",
      "trigger": "story:backlog/defined"
    }
  ]
}
```

</details>

The reply lists all seven moves; the first two are shown. Each lists who made it and when.

## Advanced: how this repo builds itself

AgentWorkflow is built with AgentWorkflow. This repo's workflow, [samples/agentworkflow.dogfood.workflow.yaml](samples/agentworkflow.dogfood.workflow.yaml), adds planning reviews, sub-tasks, separate reviewers and server-run landing to the basic one. [Explore it in the viewer](https://neurosion.github.io/AgentWorkflow/viewer/index.html?url=../workflows/agentworkflow.dogfood.json).

```mermaid
flowchart LR
  backlog -->|analyst drafts| DR[definition-review]
  DR -->|spec reviewer approves| defined
  defined -->|architect drafts| DSR[design-review]
  DSR -->|approves| architected
  architected -->|QA drafts test plan| PR[plan-review]
  PR -->|approves| TP[test-planned]
  TP -->|first task claimed| IP[in-progress]
  IP -->|all tasks done| IR[in-review]
  IR -->|code + security reviews pass, human approves| merging
  merging -->|checks pass, merged| done
  DR -. changes-requested .-> backlog
  DSR -. changes-requested .-> defined
  PR -. changes-requested .-> architected
```

| Problem | What stops it | Refusal |
|---|---|---|
| A bad plan reaches code | On a full story, a spec reviewer checks the definition, the design and the test plan before any dev starts. Each review must mark every criterion met or unmet. | `criteria-uncovered` |
| Agents read more than they need | Each role gets its own parts. The architect gets the brief, description, use cases and criteria. A task's dev gets the story's technical direction and test plan, one part at a time. | |
| An agent edits files outside its task | Each task has a file scope. A submit whose branch changes any other file is refused. | `out-of-scope-files` |
| An agent says tests pass | Submitting a code task and landing both run `dotnet format --verify-no-changes`, build and the full test suite. | `command-failed` |
| One reviewer misses a class of bug | Code review and security review are separate items. The story cannot be approved until both pass, and a reviewer cannot pass while its own findings are open. | `children-incomplete` |
| Review loops forever | Each agent review allows 2 send-backs. Then the item goes to a human. | `iterations-exceeded` |
| Work starts before what it depends on | A `depends-on` link blocks the claim. | `no-ready-task` (message names `link-unsatisfied`) |
| Approved task branches pile up | An approved or docs-only task is merged into its story branch, and the full test suite runs on the result. A dependent task's worktree starts from that branch. | finding `Merge refused: ...` |
| Landing by hand | Landing re-checks the merged tree, merges with `--no-ff`, then removes the worktree and branch. A task worktree that cleanup has to keep raises a flag. | `command-failed` |

Task file scope (dogfood YAML :699, :748-749):

```yaml
file-scope: scope
# ...
          - {command: task-changed-files, with: {base: main, story: "agents/worktrees/{item.parent}"}, as: changed}
          - {command: scope-offenders, with: {paths: "$changed"}}
```

Refusal:

```json
{
  "violations": [
    {
      "code": "out-of-scope-files",
      "message": "1 file(s) outside the item's file scope (src/AgentWorkflow.Cli/**): src/AgentWorkflow.Core/Planning/Engine.cs."
    }
  ]
}
```

Both reviewers (dogfood YAML :192-195):

```yaml
- {children: {type: code-review, all-in: [passed, retired, obsolete]}}
- {children: {type: security-review, all-in: [passed, retired, obsolete]}}
- {children: {type: code-review, any-in: passed}}
- {children: {type: security-review, any-in: passed}}
```

### In practice: one real story

`AGENTWF-US-505`: landed and obsolete stories leave no worktrees or branches behind. 13 criteria. History, abridged (2026-12-24, UTC):

| Time | Move | By |
|---|---|---|
| 05:28 | drafted, to definition-review | business-analyst-1 |
| 06:18 | changes-requested, back to backlog | spec-reviewer-1 |
| 08:08 to 08:09 | redrafted, sent back again, redrafted, approved | analyst, spec reviewer |
| 08:17 | design drafted | architect-1 |
| 08:58 | design approved | spec-reviewer-1 |
| 09:01 | test plan drafted | qa-1 |
| 09:16 | plan approved | spec-reviewer-1 |
| 09:17 to 19:09 | 3 tasks built and code-reviewed (`fire`, `scripts`, `wiring`) | dev-1, dev-2 |
| 19:09 | all tasks done, story to in-review | system |
| 19:18 | approved after code review (7,090 tests, 0 failed, 26 skipped) and security review | human-1 |
| 19:33 | landed: checks re-run, merged, worktrees removed | dev-1 |

The definition review sent the story back twice before any design work started. Among the gaps it caught: the criteria did not say that obsolete work with unmerged commits keeps its branch, or what happens to the branch when all its commits are already on main.

Source: the recorded history of the story and its code review.

## Other checks

| Check | What it does | Sample |
|---|---|---|
| Leases | A claim expires, and the work item goes back to the queue. | [03-leases](samples/features/03-leases.workflow.yaml) |
| File scope | While an agent holds a task, a hook blocks its edits outside the files the task names. Without the hook, the submit still refuses committed changes outside them. | [19-path-sets](samples/features/19-path-sets.workflow.yaml) |
| Ask a human | A workflow can offer an `ask` move. The agent files a question, and its work item waits for a human answer. | [13-ask-and-answer](samples/features/13-ask-and-answer.workflow.yaml) |
| Review limits | After too many send-backs, the work item goes to a human. | [14-bounce-cap](samples/features/14-bounce-cap.workflow.yaml) |
| Sub-tasks | A story can finish only when its tasks are settled and no flag is open. | [10-children-and-rollups](samples/features/10-children-and-rollups.workflow.yaml) |
| Dependencies | With a `depends-on` link that checks `deps-satisfied`, a work item cannot be claimed until the items it depends on are finished. | [11-links](samples/features/11-links.workflow.yaml) |

## Quick start

You need an AI tool that supports MCP, the [.NET 10 SDK](https://dotnet.microsoft.com/download) and git.

1. Install `aw` from a clone. These commands work in PowerShell, bash and zsh:

   ```sh
   git clone https://github.com/Neurosion/AgentWorkflow.git
   dotnet pack AgentWorkflow/src/AgentWorkflow.Cli -c Release -o aw-feed
   dotnet pack AgentWorkflow/src/AgentWorkflow.Mcp -c Release -o aw-feed
   dotnet tool install --global AgentWorkflow.Cli --prerelease --add-source aw-feed
   ```

   `aw` not found? Add the .NET tools folder to your PATH: [install `aw`](docs/getting-started.md#install-aw).

2. In your project folder, run setup. `<feed>` is the full path of the aw-feed folder.

   ```sh
   aw setup --source <feed>
   ```

   Setup connects your AI tool and sets up agent tokens. It asks for a passphrase to protect the private key. With no workflow file, it writes the `kanban` starter workflow, with roles `agent` and `human`. To use the dev and reviewer workflow instead, save it first: [getting started, step 1](docs/getting-started.md#1-save-the-workflow).

3. Make a token for each agent and give it to that agent. It asks for the setup passphrase.

   ```sh
   aw mint-token --env-file .agentworkflow/local.env --workflow default --role agent --actor agent-1
   ```

4. Restart your AI tool and ask the agent: **"Show me what's available."**

[Getting started](docs/getting-started.md) walks through this with a sample workflow and two agents, in about 20 minutes. Other ways to install, including downloads that need no .NET SDK: [user guide](docs/user-guide.md#setup).

## Example requests

Ask the agent in plain words. It picks the tool.

| You say | Tool | What happens |
|---|---|---|
| "Show me what's available" | `query_work_items` (`ready=true`) | Lists work items this role can take |
| "Claim the next work item" | `claim_next` | Takes the next ready work item |
| "What can I do with this work item?" | `get_item` (`include: ["moves"]`) | Lists the allowed moves and what blocks the others |
| "Move it to review" | `submit` | Makes the move, or refuses with reasons |
| "Show the workflow" | `get_workflow(view=diagram)` | Draws the workflow |
| "Show me the board" | `workflow_summary` (operator profile, `human` token) | Counts per state, who holds what, recent moves |

A workflow can also let an agent ask a human a question or report an issue: [feature samples](samples/features/FEATURES.md). Every tool: [tool reference](docs/tool-reference.md).

## Key terms

| Word | Meaning |
|---|---|
| Work item | One piece of work, stored as one file. |
| Workflow | The YAML file that lists the allowed moves. |
| State | Where a work item is now, such as `in-review`. |
| Role | A job, such as `dev` or `reviewer`. Each agent acts as one role. |
| Claim, lease | A time-limited hold on a work item. Only the holder can move it. |
| Token | A signed pass that gives an agent its role. |

More: [glossary](docs/glossary.md).

## Documentation

| To… | Read |
|---|---|
| Install and watch two agents finish a work item | [Getting started](docs/getting-started.md) |
| Look up a word | [Glossary](docs/glossary.md) |
| Copy a recipe for one feature | [Feature samples](samples/features/FEATURES.md) |
| Build a workflow, step by step | [Build a workflow](docs/build-a-workflow.md) |
| Run tests, merges or pull requests on a move | [Command examples](docs/command-examples.md) |
| Set up, run and look after it | [User guide](docs/user-guide.md) |
| Look up a workflow key | [Workflow reference](docs/workflow-reference.md) |
| Look up a tool or violation code | [Tool reference](docs/tool-reference.md) |
| Look up a command's options | [CLI reference](docs/cli-reference.md) |
| Look up a setting | [Configuration](docs/configuration.md) |
| Brief an agent | [Agent instructions](docs/agent-instructions.md) |
| Contribute | [Contributing](CONTRIBUTING.md) |
| Understand the code | [Architecture](docs/architecture.md) |
| Add a tool, guard or store | [Extending](docs/extending.md) |
| Cut a release | [Releasing](docs/releasing.md) |

## Status

Beta.

- Try it on a scratch project first.
- Run one agent session per role. Several roles in one session is untested.

## Contributing

AgentWorkflow is a C# MCP server on .NET 10. Build with `dotnet build`, test with `dotnet test`.

- Rules for commits and pull requests: [CONTRIBUTING.md](CONTRIBUTING.md)
- First build: [development setup](docs/dev-setup.md)
- Run this repo's own work through AgentWorkflow: [dogfood build workflow](docs/dogfood-build.md)

## License

[MIT](LICENSE)
