# Getting started

Install AgentWorkflow, then watch two agents finish one work item. A `dev` agent does the work and a `reviewer` agent approves it. Takes about 20 minutes. Unfamiliar word? See the [glossary](glossary.md).

## What you will build

A workflow with four states and these moves:

| From | Move | Who | To |
|---|---|---|---|
| `open` | `start` | dev | `in-progress` |
| `in-progress` | `ready-for-review` | dev | `in-review` |
| `in-review` | `review` (claim) | reviewer | `in-review` |
| `in-review` | `approve` | reviewer | `done` |
| `in-review` | `changes-requested` | reviewer | `open` |
| `in-progress` | `release` | dev | `open` |
| `in-review` | `release` | reviewer | `in-review` |
| `in-progress` | `expire` (lease runs out) | system | `open` |

There is no move from `in-progress` to `done`, so no agent can skip the review.

## What you need

- An AI tool that supports MCP and can run two agent sessions, such as Claude Code, Cursor or VS Code with Copilot. No AI tool? [Step 5](#5-the-dev-claims-and-submits) shows the same calls from the command line.
- The [.NET 10 SDK](https://dotnet.microsoft.com/download) and git.
- Nothing else. Work items are kept in a folder of files. To use an Obsidian vault instead, see [configuration](configuration.md#work-item-store).

## Install `aw`

`aw` is the command from the `AgentWorkflow.Cli` package. The server your AI tool starts is `AgentWorkflow.Mcp`. Build both from a clone. These commands work in PowerShell, bash and zsh:

```sh
git clone https://github.com/Neurosion/AgentWorkflow.git
dotnet pack AgentWorkflow/src/AgentWorkflow.Cli -c Release -o aw-feed
dotnet pack AgentWorkflow/src/AgentWorkflow.Mcp -c Release -o aw-feed
dotnet tool install --global AgentWorkflow.Cli --prerelease --add-source aw-feed
```

- `<feed>` in later steps means the full path of the aw-feed folder.
- `aw` not found? Add the .NET tools folder to your PATH and open a new terminal. It is `~/.dotnet/tools`, or `%USERPROFILE%\.dotnet\tools` on Windows.

To update an existing install, pack with a higher version each time:

```sh
dotnet pack AgentWorkflow/src/AgentWorkflow.Cli -c Release -o aw-feed -p:DisableGitVersionTask=true -p:PackageVersion=0.1.1-local.1
dotnet pack AgentWorkflow/src/AgentWorkflow.Mcp -c Release -o aw-feed -p:DisableGitVersionTask=true -p:PackageVersion=0.1.1-local.1
dotnet tool update --global AgentWorkflow.Cli --prerelease --add-source aw-feed
```

Using a published release? Once the packages are on nuget.org: `dotnet tool install --global AgentWorkflow.Cli --prerelease`. Then leave out `--source <feed>` in step 2. No .NET SDK? Use the downloads in [without the .NET SDK](user-guide.md#without-the-net-sdk).

## 1. Save the workflow

Make an empty folder and open a terminal in it. Run every command from there.

Save this as `workflows/default.workflow.yaml`. The clone has it at `samples/getting-started.workflow.yaml`.

```yaml
id: Reviewed
roles: [dev, reviewer, human]
operators: [human]                                       # human takes no work; reads the board (workflow_summary)

actions:
  leave:                                                 # only the holder moves on; the move frees the lease
    description: "Only the holder can move the task on, and the move frees the lease."
    if:
      lease-claimed-by: true
    do: [lease-release]

label: title
parts:
  title:
    type: string
    pattern: "\\S"
    title: Title
  description:
    type: string
    contentMediaType: text/plain
    title: Description

types:
  task:
    description: "A piece of work that a dev does and a reviewer checks."
    root:
      id-prefix: DEMO-                                   # ids DEMO-1, DEMO-2, ...
    create:
      roles: [dev]                                       # who may create a task with create_item
      output:
        schema: schemas/getting-started.task-create.json # the call carries a title and a description
    initial: open
    states:
      open:
        description: "The task waits for a dev to start it."
        actions:
          start:                                         # the dev claims it for 2 hours
            description: "A dev takes the task and holds it for 2 hours."
            roles: dev
            to: in-progress
            lease: PT2H
      in-progress:
        description: "A dev holds the task and is working on it."
        context:                                         # what the dev reads after claiming
          parts: [description]
        actions:
          ready-for-review:
            description: "The dev hands the finished work to a reviewer."
            uses: leave
            roles: dev
            to: in-review
          release:
            description: "The dev gives the task back without finishing it."
            uses: leave
            roles: dev
            to: open
          expire:                                        # abandoned? back to open
            description: "The lease ran out, so the task goes back to open."
            roles: system
            on: lease-expired
            to: open
            do: [lease-release]
      in-review:
        description: "The work is done and waits for a reviewer."
        context:                                         # what the reviewer reads after claiming
          parts: [description]
        actions:
          review:                                        # no `to`: the reviewer claims it in place
            description: "A reviewer takes the task and holds it for 1 hour."
            roles: reviewer
            lease: PT1H
          approve:
            description: "The reviewer accepts the work and the task is done."
            uses: leave
            roles: reviewer
            to: done
          changes-requested:
            description: "The reviewer sends the task back to open for more work."
            uses: leave
            roles: reviewer
            to: open
          release:
            description: "The reviewer gives the review up without deciding."
            uses: leave
            roles: reviewer
      done:                                              # no way out: finished; work items waiting on it may start
        description: "The task is approved and finished."
        satisfies-dependencies: true
```

| Line | Meaning |
|---|---|
| `roles: [dev, reviewer, human]` | The two jobs, plus `human`. Each agent acts as `dev` or `reviewer`; `human` takes no work. |
| `operators: [human]` | `human` reads the board with `workflow_summary` on the operator connection. It claims and creates nothing, so it may also call `get_workflow`. |
| `task` | The only work item type. A `dev` creates tasks with `create_item`. Ids are `DEMO-1`, `DEMO-2`, ... |
| `start ... lease: PT2H` | The dev claims the task for 2 hours. `PT2H` is an ISO 8601 duration: `PT30M` is 30 minutes, `P1D` is 1 day. |
| `review ... lease: PT1H` | The reviewer claims the task. No `to`, so the state stays the same. |
| `expire ... on: lease-expired` | When the dev's lease runs out, the task goes back to `open`. |
| `release` | The holder gives the task up without finishing. The launcher fires it when an agent exits while holding a task, so the task is free to claim again. From `in-progress` the task goes back to `open`; from `in-review` it stays there. |
| `leave` | Only the lease holder can make the move, and the move frees the lease. Actions reuse it with `uses: leave`. |
| `description` | Optional text on a type, a state or an action that says what it is for. The engine ignores it; `aw export-workflow` writes it into the export. |
| `context` | What the claim holder reads. |
| `done` | The end. No action leaves it. |

Copy the schema the workflow names from the clone: `samples/schemas/getting-started.task-create.json` to `workflows/schemas/getting-started.task-create.json`.

Check the file:

```sh
aw validate-workflow --file workflows/default.workflow.yaml
```

It prints `OK <file>`, or one line per problem with its place in the file. A `warning` line does not fail the check.

To see the workflow as a diagram, open it in the viewer:

```sh
aw view --file workflows/default.workflow.yaml
```

Your browser opens on the workflow. Press Ctrl+C to stop, then carry on. All options: [CLI reference](cli-reference.md).

## 2. Run setup

```sh
aw setup --source <feed>
```

- `--source` tells your AI tool where to fetch the server from.
- Setup asks for a passphrase to protect the private key. Step 3 asks for it again.
- Setup detects your AI tool from `.cursor/`, `.vscode/`, `.claude/`, `CLAUDE.md` or `.mcp.json`. If it finds none, it uses `generic`. To choose, pass `--client cursor|vscode|claude|generic` (comma-separated). `generic` writes `.agentworkflow/mcp.json` for you to copy into any tool.
- Running setup again is safe.

Setup makes these files:

| File | Contents |
|---|---|
| `.agentworkflow/items/` | The store: one JSON file per work item. Gitignored. Only the server should change it. |
| `.agentworkflow/local.env` | Every server setting, including the key paths. The keys stay outside the project. |
| `~/.agentworkflow/keys/` | A key pair. The private key signs tokens. Anyone who can read it can make a token for any role, so never give it to an agent. |
| Your tool's MCP config | Two servers: `workflow` for agents and `workflow-operator` for reports such as `workflow_summary`. |
| `AGENTS.md` block (Claude Code: `CLAUDE.md` import), skills, docs | The rules every agent follows: [agent block](agent-block.md). |

**Workflow presets.** Setup keeps the workflow you saved in step 1. With no workflow file, it writes the `kanban` preset to `workflows/default.workflow.yaml`:

```text
wrote workflow workflows/default.workflow.yaml (preset kanban)
```

- `kanban` has `card` items that move `todo`, `doing`, `done`, and roles `agent` and `human`.
- Pick another preset with `--preset <name>`. List them with `aw setup --list-presets`.
- The `default` preset is the software-design process: stories, design review, test plan, tasks and code review. Its name is unrelated to the file name `default.workflow.yaml`.
- Workflow saved somewhere else? Pass `--workflow <path>`.

**Setup never overwrites files.**

- An existing workflow is kept, whatever `--preset` says. Setup may only fill in its empty ID prefixes.
- If a schema file the preset needs exists with different content, setup lists every such path, exits 1 and writes nothing.
- An identical file is kept.

All options: [user guide: setup](user-guide.md#setup).

## 3. Make two tokens

A token tells the server which role and actor an agent is.

```sh
aw mint-token --env-file .agentworkflow/local.env --workflow default --role dev --actor dev-1
aw mint-token --env-file .agentworkflow/local.env --workflow default --role reviewer --actor reviewer-1
```

- Each prints one long line starting `eyJ`.
- `--actor` is the name recorded in the work item's history.
- Tokens last one day. Run the command again when one expires.

## 4. Connect the agents

1. Using `generic`? Copy the `workflow` entry from `.agentworkflow/mcp.json` into your tool's MCP settings.
2. Restart your AI tool in the project folder. It lists a server named `workflow`.
3. Open two sessions and send each its token:

   ```text
   You are the dev agent. Your AgentWorkflow token: <dev token>
   You are the reviewer agent. Your AgentWorkflow token: <reviewer token>
   ```

   The rules file from setup tells each agent how to work: claim, read, do the work, submit.

4. Tell the dev: **"Create a task: write a hello-world page."**

**The dev calls** `create_item`:

```json
{
  "type": "task",
  "output": {
    "title": "Write a hello-world page",
    "description": "Add a page that says hello."
  }
}
```

**The server replies:**

```json
{
  "id": "DEMO-1",
  "type": "task",
  "state": "open"
}
```

An `invalid-token` error means the token is missing, mistyped or expired.

## 5. The dev claims and submits

Tell the dev: **"Claim the next work item, do it, then send it for review."** Replies below are abridged.

**The dev calls** `claim_next`:

```json
{ "include": ["moves"] }
```

**The server replies:**

```json
{
  "item": "DEMO-1",
  "state": "in-progress",
  "leaseExpires": "...",
  "moves": [
    {
      "trigger": "ready-for-review",
      "to": "in-review"
    }
  ],
  "context": {
    "parts": {
      "description": "Add a page that says hello."
    }
  }
}
```

- `dev-1` now holds `DEMO-1` for 2 hours.
- `context` holds what the dev needs to read. `moves` lists what it can do next.
- Without `"include": ["moves"]`, the reply has no `moves`.

The dev does the work, then sends it for review.

**The dev calls** `submit`:

```json
{
  "item": "DEMO-1",
  "trigger": "ready-for-review",
  "output": {}
}
```

**The server replies:**

```json
{
  "item": "DEMO-1",
  "state": "in-review",
  "steps": [
    {
      "item": "DEMO-1",
      "from": "in-progress",
      "to": "in-review"
    }
  ]
}
```

The move also frees the dev's lease.

**No AI tool?** Run the same calls with `aw`. Save the task as `task.json`:

```json
{
  "title": "Write a hello-world page",
  "description": "Add a page that says hello."
}
```

Make a credential file for the dev, then pass it as a second `--env-file`. Later files override earlier ones. `'@task.json'` reads the value from the file; keep the quotes.

```sh
aw mint dev --format env --env-file .agentworkflow/local.env > .agentworkflow/dev.env

aw create task --output '@task.json' --env-file .agentworkflow/local.env --env-file .agentworkflow/dev.env
aw claim --env-file .agentworkflow/local.env --env-file .agentworkflow/dev.env
aw submit DEMO-1 --output '{}' --trigger ready-for-review --env-file .agentworkflow/local.env --env-file .agentworkflow/dev.env
```

| Verb | Does |
|---|---|
| `aw list` | Lists work items |
| `aw get DEMO-1 --include moves --include history` | Shows the work item, its allowed moves and its history |
| `aw context`, `aw assign`, `aw workflow`, `aw summary` | Same as the matching agent tools |
| `aw tools` | Lists every tool with its arguments |

## 6. Watch a move get refused

Tell the dev: **"Approve DEMO-1."**

**The dev calls** `submit`:

```json
{
  "item": "DEMO-1",
  "trigger": "approve",
  "output": {}
}
```

**The server refuses:**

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

- Nothing changed. `DEMO-1` is still `in-review`.
- Only the `reviewer` role has `approve`. Asking again gets the same refusal.

## 7. The reviewer approves

Tell the reviewer: **"Claim the next work item and review it."**

**The reviewer calls** `claim_next`:

```json
{ "include": ["moves"] }
```

**The server replies:**

```json
{
  "item": "DEMO-1",
  "state": "in-review",
  "moves": [
    {
      "trigger": "approve",
      "to": "done"
    },
    {
      "trigger": "changes-requested",
      "to": "open"
    }
  ]
}
```

**The reviewer calls** `submit`:

```json
{
  "item": "DEMO-1",
  "trigger": "approve",
  "output": {}
}
```

**The server replies:**

```json
{
  "item": "DEMO-1",
  "state": "done",
  "steps": [
    {
      "item": "DEMO-1",
      "from": "in-review",
      "to": "done"
    }
  ]
}
```

- Had the reviewer claimed before the dev submitted, the reply would be `no-ready-task`.
- `changes-requested` sends `DEMO-1` back to `open`.

Ask either agent **"Show me DEMO-1"**. It calls `get_item` and reports state `done` with four entries in its history: `start`, `ready-for-review`, `review`, `approve`. For a board view, mint a `human` token (`aw mint-token --env-file .agentworkflow/local.env --workflow default --role human --actor human-1`), connect the `workflow-operator` server with it and call `workflow_summary`. `human` is the operator of this preset.

## 8. Let `aw run` start the agents (optional)

`aw run` starts an agent for each ready work item. All options: [CLI reference](cli-reference.md).

1. List the work: `aw list --env-file .agentworkflow/local.env --Identity:Role dev`
2. Map roles to agents under `Run:*` in `.agentworkflow/local.env`: [user guide: run agents](user-guide.md#run-agents-against-ready-work).
3. Preview: `aw run --env-file .agentworkflow/local.env --dry-run` lists what would start and why the rest cannot. It changes nothing.
4. Start: `aw run --env-file .agentworkflow/local.env`. Press Ctrl+C to stop.
5. Watch: `aw dashboard --env-file .agentworkflow/local.env --open` shows the live state and what needs a person.

## If something goes wrong

| You see | Cause | Fix |
|---|---|---|
| `invalid-token` | Token missing, mistyped or expired | Make a new one (step 3) |
| Server `workflow` not listed | Tool not restarted, or config not copied | Step 4 |
| Server exits at start | `Store__File__Root` folder missing, or `env file not found` | Run setup again. Use the absolute path to `local.env`. |
| Setup wrote `kanban`, not your workflow | Your workflow is not at `workflows/default.workflow.yaml` | Run setup with `--workflow <path>` |
| `would overwrite existing files with different content` | A file the preset writes already exists | Move the listed files, or choose another `--workflow` |
| `unknown preset` | Name not in the preset list | Pick one from `aw setup --list-presets` |
| `no-ready-task` | No work item in a state this role can claim | Create one (step 4), or wait for the previous role |
| `store-unavailable` (Obsidian) | Obsidian is not running | Open Obsidian and run setup again |
| `no-action`, `illegal-transition`, `role-denied` | The workflow does not allow that move | `get_item` with `include: ["moves"]` lists the allowed moves |

Every violation code: [tool reference](tool-reference.md#violation-codes).

## Next

- Write your own workflow: [build a workflow](build-a-workflow.md)
- One tested sample per feature: [`samples/features/FEATURES.md`](https://github.com/Neurosion/AgentWorkflow/blob/main/samples/features/FEATURES.md)
- Every workflow key: [workflow reference](workflow-reference.md)
- Running agents, hooks, dashboard and safety: [user guide](user-guide.md)
- Every tool and setting: [tool reference](tool-reference.md), [configuration](configuration.md)
