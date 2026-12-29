# User guide

Install, connect, run and recover AgentWorkflow. First time? Start with [getting started](getting-started.md). Words: [glossary](glossary.md).

| Need | Page |
|---|---|
| Workflow YAML | [workflow reference](workflow-reference.md) |
| Tools agents call | [tool reference](tool-reference.md) |
| Every `aw` command | [CLI reference](cli-reference.md) |
| Export a workflow as JSON | [workflow export](https://github.com/Neurosion/AgentWorkflow/blob/main/docs/workflow-export.md) |
| Every setting | [configuration](configuration.md) |
| The agent loop | [agent instructions](agent-instructions.md) |
| Internals, building from source | [architecture](https://github.com/Neurosion/AgentWorkflow/blob/main/docs/architecture.md), [dev setup](https://github.com/Neurosion/AgentWorkflow/blob/main/docs/dev-setup.md) |

## Supported systems

| System | Release builds |
|---|---|
| Windows | `win-x64`, `win-arm64` |
| macOS (Apple silicon) | `osx-arm64` |
| Linux | `linux-x64`, `linux-arm64`, `linux-musl-x64` |

The beta supports Windows and Linux. The macOS build is published and is not part of the beta.

- **Runtime:** the .NET 10 SDK, for `dotnet tool install` and `dotnet dnx`. The release binaries run without .NET, but the server entry `aw setup` writes by default runs `dotnet dnx`, so it needs the SDK too ([without the .NET SDK](#without-the-net-sdk)).
- **Hooks** on Windows need Git Bash ([optional hooks](#optional-hooks)).
- **Obsidian store** needs Obsidian 1.12.4 or later with its command line registered ([configuration](configuration.md#work-item-store)).

### Without the .NET SDK

1. From the [latest release](https://github.com/Neurosion/AgentWorkflow/releases/latest), download both archives for your system: `agentworkflow-cli-v<version>-<rid>` and `agentworkflow-mcp-v<version>-<rid>` (`.zip` on Windows, `.tar.gz` elsewhere).
2. Unpack them.
   - Save `AgentWorkflow.Cli` as `aw` (Windows: `aw.exe`) in a folder on your PATH.
   - Put `AgentWorkflow.Mcp` (Windows: `AgentWorkflow.Mcp.exe`) in a folder where it stays.
3. Run [setup](#setup) with the server path: `aw setup --Run:Server:Command <full path of AgentWorkflow.Mcp>`. The server entries then start that file.
4. A later `aw setup` without the option writes `dotnet` again. To keep your server, add this line to `.agentworkflow/local.env` ([`Run:Server`](configuration.md#run-server)):

```text
Run__Server__Command=<full path of AgentWorkflow.Mcp>
```

## Setup

### 1. Work-item store

| Store | What it is |
|---|---|
| `file` (default) | A folder of files. Nothing to install. |
| `obsidian` | An Obsidian vault, driven through the Obsidian command line. |

Settings and caveats: [configuration](configuration.md#work-item-store).

### 2. Server

Your AI tool starts the server; `aw setup` writes that config. Two routes:

| Route | Commands |
|---|---|
| .NET 10 SDK | `dotnet dnx AgentWorkflow.Mcp --prerelease --yes` fetches and runs the server package. Install `aw` once with `dotnet tool install --global AgentWorkflow.Cli --prerelease` (add `--add-source <feed>` while the package is not on nuget.org). |
| Release binaries | Self-contained `aw` and server files; no .NET needed. Tell setup where the server is: [without the .NET SDK](#without-the-net-sdk). |

Building from source or testing a local pack: [local pack](https://github.com/Neurosion/AgentWorkflow/blob/main/docs/dev-setup.md#local-pack). Settings and startup failures: [configuration](configuration.md).

### Minting identity tokens

A token fixes an agent's workflow, role and actor. One server process serves whichever agent's token comes with each call, so mint one token per agent:

```sh
aw mint-token --env-file .agentworkflow/local.env --workflow default --role dev --actor dev-1
```

The command prints one ES256 token signed with the private key found next to the public key named in `--env-file`. With no public key configured, the key is `<keys-dir>/<workflow>.private.pem`. Options and key lookup: [configuration](configuration.md#tokens-and-keys).

- `--roles dev,qa --actor run1` prints a JSON object of role to token.
- Tokens expire after `Session:Lifetime` (default one day). Mint a new one when it lapses.
- A token not signed with the private key fails verification.
- Each agent passes its token as the visible `token` argument on every call ([agent instructions](agent-instructions.md)). Nothing on the server stops an agent from using another agent's token.
- Whoever can read the private key can mint any role. Deny agents `~/.agentworkflow/keys/` in their host permissions ([trust](configuration.md#trust)).
- Minting is never an MCP tool. An orchestrator mints its subagents' tokens with `aw mint <role>[,<role>] --actor <run-id>` (the `mint-role-tokens` skill walks through it). `/act-as <role> <action> <item>` is the user-only way to act as one role.
- A launcher that starts one server per agent sets that agent's token as `Identity__Credential` in the server's `env`: [configuration: connection](configuration.md#connection).

### 3. Your AI tool

Run `aw setup --client claude --store file` ([every flag](cli-reference.md#setup)). It detects your tool, writes its MCP config, `.agentworkflow/local.env`, agent rules and skills, and a workflow preset when the project has none (default `kanban`; `--preset <name>`, `--list-presets`; the `default` preset is the software-design process). It never overwrites an existing workflow and is safe to re-run.

Setup writes two server entries: `workflow` for the agents, and `workflow-operator`, the same entry plus `--Server:Profile operator` at the end of `args`.

| `--client` | MCP config | How the server gets its settings | Agent rules | Skills |
|---|---|---|---|---|
| `cursor` | `.cursor/mcp.json` (`mcpServers`) | `--env-file ${workspaceFolder}/.agentworkflow/local.env` | `AGENTS.md` block | `.agents/skills/` |
| `vscode` | `.vscode/mcp.json` (`servers`, `type: stdio`) | same | `AGENTS.md` block | `.agents/skills/` |
| `claude` | `.mcp.json` (`mcpServers`, `type: stdio`) | `--env-file <absolute path to local.env>` | `.claude/agentworkflow.md`, `@`-imported from `CLAUDE.md` | `.claude/skills/` |
| `generic` | `.agentworkflow/mcp.json`: copy its entry into your tool's config | `--env-file <absolute path>` | `AGENTS.md` block | `.agents/skills/` |

By hand, the `workflow` entry is the same in every tool except the outer key (`mcpServers` in most, `servers` in VS Code):

```json
{
  "mcpServers": {
    "workflow": {
      "command": "dotnet",
      "args": [
        "dnx",
        "AgentWorkflow.Mcp",
        "--prerelease",
        "--yes",
        "--",
        "--env-file",
        "/abs/project/.agentworkflow/local.env"
      ]
    }
  }
}
```

Installed `aw` from a clone? Add `"--add-source", "<feed>"` to `"args"`, before `"--yes"`.

[Env file format and lookup](configuration.md#env-file). Keep secrets and credentials out of committed files.

#### Optional hooks

Hooks suit tools that run a command before an edit or after a shell command (Claude Code today). For Claude Code, setup adds the file-scope hook to `.claude/settings.json` when the workflow gives a type a `file-scope:` part. Other wiring: `samples/claude-code/settings.json`. Tools without hooks rely on the agent calling `check_file_scope` before editing.

- File-scope hook: `aw hook pre-tool-use --role dev --actor dev-1` blocks edits outside the item's scope. Only exit 2 blocks, so copy the `PreToolUse` command from the sample settings. Needs `aw` on the PATH, Git Bash on Windows and a hook `timeout` above `Hook:Timeout`.
- Repeated-command hook: `aw hook post-tool-use` nudges on the third run of one command in a session. Advisory only.
- Options and behavior: [CLI reference](cli-reference.md). Problems: [troubleshooting](#troubleshooting).

## Check the install

Run in the project folder after `aw setup`:

```sh
aw --version
aw validate-workflow --file workflows/default.workflow.yaml
aw list --env-file .agentworkflow/local.env --Identity:Role human
```

| Command | Good result |
|---|---|
| `aw --version` | A version number, exit 0. |
| `aw validate-workflow` | `OK <file>`, exit 0. A `warning` line does not fail it. |
| `aw list` | Asks for the signing key passphrase, then prints the items as JSON. A new store prints `{"items":[],"truncated":false}`. `human` is a role of the default `kanban` preset; use a role of your own workflow. |

- These commands run `aw` only and start no server.
- A `workflow` entry with `"command": "dotnet"` needs the .NET 10 SDK ([without the .NET SDK](#without-the-net-sdk)).
- Then restart your AI tool. It lists a server named `workflow`.
- A command prints an error? Look it up in [troubleshooting by message](#troubleshooting-by-message).

## Day-to-day

Reports come from the operator connection: a second server started with `Server:Profile=operator` (env `Server__Profile=operator`, same settings otherwise), used with a token for a role in the workflow's `operators:` list. Without `operators:`, the roles that hold no claim qualify. Both starter presets, `kanban` and getting-started, declare `operators: [human]`, so use a `human` token on the operator connection. Operator tools and launch profiles: [tool reference](tool-reference.md#two-launch-profiles).

| I want | Call | Notes |
|---|---|---|
| Where things stand (operator) | `workflow_summary()` | Counts per type and state, live and expired leases, `transitions`. `from` and `to` filter them. |
| Dangling links (operator) | `check_relations()` | Read-only lint; empty `findings` means clean. |
| One item | `get_item(item)` | State, title and inline parts, parent, lease, assignee, priority. Add parts with `include` ([reply parts](tool-reference.md#reply-parts-include)). |
| The workflow | `get_workflow()` | A type index. `get_workflow(type)` outlines one type; `view=diagram` gives a state diagram. |
| What is ready to claim | `query_work_items(ready=true)` | Every item ready for the role, in claim order, without leasing it. |
| Send-backs | `query_work_items(sentBack=true, groupBy="stage")` | Review send-backs per type and stage. |
| Create work | `create_item(type, output)` | Needs a type with `root` and `create` naming your role. Returns `{id, type, state}`. Sample: `samples/features/12-create.workflow.yaml`. |
| Assign | `assign(item, role)` | State and lease stay. A blank assignee unassigns. |

An operator tool called by another role returns `role-denied`.

Answer a decision. An agent's `ask` files a `decision` child and parks the asker. Find open ones, then answer; the asker resumes on its own:

```text
query_work_items {"fields": {"type": "decision", "status": "open"}}
submit {"item": "<decision id>", "output": {"answer": "..."}, "trigger": "answer"}
```

Sample: `samples/features/13-ask-and-answer.workflow.yaml`.

- A stale lease expires on its own. The next `claim_next` (or `query_work_items` with `ready=true`) sweeps it back where the workflow has an expiry action: its effects and parent rollups run as for a normal move. Without one, the next claim takes the item. Leases and round limits: [workflow reference](workflow-reference.md#leases).
- A running server keeps the workflow it loaded. Restart it after editing the YAML.

## Run agents against ready work

`aw run` starts an agent for each ready item and keeps going until nothing is ready or you stop it. The server holds no run state. All options: [CLI reference](cli-reference.md#run).

```sh
aw run --env-file .agentworkflow/local.env [--dry-run]
```

Settings live under `Run:*` ([configuration](configuration.md#run-aw-run)). Smallest setup, one agent for one role:

```text
Run__Agents__claude__Kind=cli
Run__Agents__claude__Command=claude
Run__Roles__dev__Agent=claude
Run__Limits__WallClock=00:30:00
```

`00:30:00` is hours:minutes:seconds, so 30 minutes.

### Each tick

The launcher reads the store afresh, claims one ready item per mapped role as that agent's own actor, derives a credential for that role, actor and item from the run grant, and starts the agent with its own server (`Identity__Credential` in the agent's server config). Leases are renewed while the agent runs. The agent never holds the private key, and its server refuses any call that names a different item.

### Passphrase and isolation

- `aw run` asks for the signing key passphrase once at start. With no console it refuses; CI opts in through `Session:Passphrase:From` ([configuration](configuration.md#isolation)).
- Agents run as your OS account unless you pair them with a container, VM or separate account. `setup` warns while `Run:Isolation` is `same-account`. Steps and risks: [configuration: isolation](configuration.md#isolation).

### Dry run

`--dry-run` lists what would start and why the rest cannot. It claims, mints and writes nothing, runs no command (a `before` veto is not shown) and needs no signing key.

### Limit a run

| Option | Effect |
|---|---|
| `--item <id>`, `--type <type>` (repeatable), `--priority-at-most <n>` | Restrict which ready items start. They combine with AND, and `--dry-run` shows the same selection. |
| `--max-launches <n>` | Stops after exactly n starts. |
| `--max-tokens <n>` | Soft run-wide cap: no new start once finished agents used n tokens. It cannot stop running agents. |

When a cap withheld a start, the summary says `stopped by <cap>`.

Each agent gets a prompt template filled with its item. Placeholders, `--prompt-var-<name>` and `Run:Prompt:TemplateFile`: [configuration: prompt](configuration.md#prompt).

Retries and escalation. An exit that leaves the item unchanged, or fails, spends one attempt. Progress resets the count. At `Run:Retry:Max` the item is escalated with the configured move (default `ask`): a decision item reaches the human inbox with the reason. Answer it as usual ([day-to-day](#day-to-day)); the next `run` picks the item up again.

Caps. Wall clock, turns and tokens stop the agent, and the run log records which cap fired. `cli` agents count input, output and cache-creation tokens (cache reads excluded) and enforce `MaxTurns`. For `acp` agents the token cap is best effort and `MaxTurns` does not apply. Unknown usage is logged as `unknown` ([configuration](configuration.md#tokens-turns-and-credentials)).

Stop and restart. Ctrl+C or the `Run:Stop:File` flag stops new starts and kills running agents as a process tree. Leases are released best effort, else left to expire. Run `aw run` again to restart. Items that advanced, or whose lease another holder still has, get no agent.

**Run log and counters.** Each launch appends one JSON line (item, role, agent, attempt, usage, transcript, outcome) to `Run:Log:Path`. When the agent reports them the line also holds `stopReason`, `promptChars` and the token split `input`, `output`, `cacheCreation`, `cacheRead` (see [configuration](configuration.md#run-log)); unreported fields are omitted.

- The log is audit and restart state only. Deleting it, the stop file or the agents' temp folders never changes workflow state.
- By default attempt counters live in memory and reset on restart. A launcher that crashes and restarts in a loop can retry an item past `Retry:Max`.
- `Run:ResumeCounters=true` rebuilds the counters from the log. A missing or unreadable log resets them to 0 with a warning, and the run proceeds.

### The workflow must fit the launcher

- Declare a `release` move for the run's role in each claimable state. After every launch the launcher fires `release`. Without the move the lease stays held until it expires, and the item cannot be retried or claimed sooner.
- Put `lease-release` in the `do:` list of the `ask` or escalation move. Each launch is a new actor, so a lease kept across the question strands the item until it expires, even after the human answers.

Lines the run prints, only when there is something to report:

| Line | Meaning |
|---|---|
| `release refused: <item>: <codes>` | The release was refused and the lease was left unfreed: the run's actor still holds it. |
| `failed: <item>: <reason>` | The item's read failed, or its agent run or post-run read threw. The item is skipped and counted against `Retry:Max`. |

### Known limits

- The agent runs as your OS user, so its shell can read the private key file. Other same-user risks: [residual risks](configuration.md#isolation).
- A launcher killed hard can leave its child agents orphaned. Their credential still lapses at the wall-clock cap plus one minute, after which their server refuses every call.
- An unreadable item (malformed note) fails that launch with `corrupt-item`. Searches leave it out and name it in an `unreadable` list ([violation codes](tool-reference.md#violation-codes)). Repair or remove the note.
- A store I/O error while reading an item (`IOException`) is not caught there and can end the run with an error.
- The credential is never written to the run log or a transcript.

## Work-item commands from a shell

`aw` runs the server's tools from a shell. The verbs call the same code the MCP server does, inside the `aw` process: no server runs, and a call answers and refuses exactly as the matching tool. Every command is `aw <command>`; options: [CLI reference](cli-reference.md#tool-verbs).

| Verb | Tool |
|---|---|
| `list --fields type=story --fields state=backlog` | `query_work_items` |
| `get <item>` | `get_item` |
| `claim [item]` | `claim_next` |
| `submit <item> --output @out.json` | `submit` |
| `create --type <type> --output @item.json` | `create_item` |
| `context`, `assign`, `workflow`, `summary` | The tool of the same name |
| `call <tool> ...`, `tools` | Any tool; list every tool with its parameters |

Arguments come from the tool's input schema (`--name value`, `@file` or `@-` for a file or stdin). Identity comes from the `Identity:*` settings (`--Identity:Role human`, `Identity__Role` or `--env-file`): [configuration: aw verbs](configuration.md#aw-verbs). Output is the tool's JSON on stdout. A failure goes to stderr with an [exit code](cli-reference.md#tool-verb-exit-codes).

### Mint a token for a shell

```sh
aw mint human --format env --env-file .agentworkflow/local.env > human.env
aw list --env-file .agentworkflow/local.env --env-file human.env
```

`--format env` prints `Identity__Credential=<token>` for one role, so `human.env` layers onto your config. `--env-file` repeats; later files override earlier ones.

Agents must not mint. `setup` merges deny rules into `.claude/settings.json` (the key directory, `mint-token`, `mint`). A rule is a guard and not a boundary: keep the private key unreadable by the agents' OS user.

### The loop in bash and PowerShell

One `card` through create, list, get, claim and submit, on the default `kanban` preset. Run it in the project folder. The two blocks do the same steps. bash needs `jq`; PowerShell means 7.3 or later.

bash:

```bash
# 1. Wire the project, then mint an identity into an env file (.agentworkflow/ is gitignored).
aw setup --store file
aw mint agent --format env --env-file .agentworkflow/local.env > .agentworkflow/agent.env
envs=(--env-file .agentworkflow/local.env --env-file .agentworkflow/agent.env)

# 2. Create, with the JSON inline.
id=$(aw create card --output '{"title":"Try the loop","description":"She said \"héllo\""}' "${envs[@]}" | jq -r .id)

# 3. List, get, claim.
aw list --fields type=card "${envs[@]}"
aw get "$id" "${envs[@]}"
aw claim "$id" "${envs[@]}"

# 4. Submit with the output read from a file: back to todo.
echo '{}' > out.json
aw submit "$id" --output @out.json --trigger return "${envs[@]}"

# 5. Claim again and submit with the output piped on stdin: done.
aw claim "$id" "${envs[@]}"
echo '{}' | aw submit "$id" --output @- --trigger finish "${envs[@]}"
```

PowerShell:

```powershell
# 0. UTF-8 for text piped to aw and read back from it, so non-ASCII survives.
$OutputEncoding = [Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

# 1. Wire the project, then mint an identity into an env file (.agentworkflow/ is gitignored).
aw setup --store file
aw mint agent --format env --env-file .agentworkflow/local.env > .agentworkflow/agent.env
$envs = '--env-file', '.agentworkflow/local.env', '--env-file', '.agentworkflow/agent.env'

# 2. Create, with the JSON inline.
$id = (aw create card --output '{"title":"Try the loop","description":"She said \"héllo\""}' @envs | ConvertFrom-Json).id

# 3. List, get, claim.
aw list --fields type=card @envs
aw get $id @envs
aw claim $id @envs

# 4. Submit with the output read from a file: back to todo. Quote '@...': a bare @ is PowerShell syntax.
Set-Content out.json '{}'
aw submit $id --output '@out.json' --trigger return @envs

# 5. Claim again and submit with the output piped on stdin: done.
aw claim $id @envs
'{}' | aw submit $id --output '@-' --trigger finish @envs
```

- `aw mint` asks for the signing key passphrase. The env file holds a token, so keep it out of commits. The token expires ([minting](#minting-identity-tokens)); mint again when calls exit 2.
- Stdin (`@-`) is read as UTF-8; invalid bytes exit 2. PowerShell encodes piped text with `$OutputEncoding`, so set it as in step 0.
- Windows PowerShell 5.1 drops the quotes inside inline JSON. Pass `--output '@file'` or `--output '@-'`.
- In a script, branch on the exit code. bash `set -euo pipefail` stops on any failure; PowerShell does not, so check `$LASTEXITCODE` after each call.

## Acceptance criteria and review results

Criteria get stable IDs (`- AC<n>: text`), numbered by the server. A reviewer accounts for every criterion in `met` or `unmet`; one in neither is refused. Each `unmet` one needs a reason in `unmet-reasons`. Unmet criteria become findings, so you see which failed and why. Authors: [workflow reference](workflow-reference.md#acceptance-criteria-and-review-coverage).

## Find recurring friction (`aw improve`)

`aw improve` reads the work-item store. It needs no agent, token or running server, and never edits prompts or workflow files: a person applies the fix. Settings: [configuration](configuration.md#improve-aw-improve).

```text
aw improve detect|intake|verify [--format text|json] [--env-file <path>]
```

| Subcommand | What it does | Exit |
|---|---|---|
| `detect` | Per item of `Improve:Detect:Types`, measures send-backs, loops, time in state and escalations over the last `WindowDays`. | 1 when an item reaches a threshold |
| `intake` | Groups open flags by signature and files one improvement per group. The only command that writes. | |
| `verify --item <id>` | Once the improvement has been applied for the window, counts open flags with its signature. | 1 at `Thresholds:Recurrence` or more; 4 while the window is open |

`intake` needs a workflow that declares the improvement type and a move on the anchor item that files it. `samples/improve.env.example` holds matching settings: `aw improve intake --env-file samples/improve.env.example`. All exit codes and the signature rules: [CLI reference](cli-reference.md#improve).

## Dashboard (no agent needed)

```sh
aw dashboard --env-file .agentworkflow/local.env --open
```

`dashboard [--env-file <path>] [--port 5050] [--role human] [--open]` serves a page on `http://127.0.0.1:<port>/` straight from the work-item store. It needs no agent, token or running MCP server. It acts as the `--role` human: **Change state** and **Release** go through the same `submit` rules as any agent, and refusals show inline.

- Needs you: items whose state waits on the role, with their text sections and the moves it can fire. It does not write; act with `submit`.
- Workflow: one state diagram per item type with item counts, leases, send-backs and move counts per edge.
- Problem paths: up to 20 items that looped back, were sent back, had 3+ failed calls or about 100k+ tokens, each with a sequence diagram.
- Live calls and call size, from the [call log](configuration.md#logs-and-telemetry): totals grouped by `tool`, `role`, `actor`, `item`, `workflow`, `outcome` or `hour`. Token figures are estimates (bytes divided by 4).
- If the workflow runs commands, the env file needs the same `Commands__Path` (and `Worktree__RepoRoot`) as the MCP server, or the page shows `Command ... is not configured on this server`.
- `setup --client vscode` adds a **Workflow dashboard** task to `.vscode/tasks.json`. Your other tasks stay; comments in the file are lost.

Options: [CLI reference](cli-reference.md#dashboard).

### Telemetry (opt-in)

Set `OTEL_EXPORTER_OTLP_ENDPOINT` (env file or process environment) and every host exports metrics, traces and logs. Unset, nothing is exported. The bundled Grafana dashboard `deploy/grafana/dashboards/agentworkflow.json` reads these series. Instruments, tags and span names: [configuration](configuration.md#telemetry).

## Task branches and the story branch

This applies to the sample workflow `samples/agentworkflow.workflow.yaml` and its commands in `samples/commands.yaml`. A story collects its tasks' code on the story branch `agents/worktrees/<story id>`. Nobody picks a base branch or merges task branches by hand.

- A task approved by code review, or a docs-only task submitted with `submitted-light`, moves to `merging`. The server merges `task/<task id>` in a throwaway worktree and runs the full test suite there. A pass moves the story branch and the task is `done`, with the commit in `merge-commit`.
- A conflict, a failed test or a run with no test results leaves the story branch unchanged. The task returns to `backlog` with a finding `Merge refused: <kind>` naming the files or tests. A story branch that is checked out, or that moved during the merge, is refused as branch-unavailable.
- Claiming a task first merges its finished dependencies that the story branch lacks, then cuts the worktree from the story branch (from `main` while there is none). A task cannot be claimed while a dependency is unfinished, or while a dependency of another story is not on `main`.
- Claiming a refused task again brings the story branch into its worktree (`main` when the story has no branch yet), with conflicts left marked. Resolve them, commit and submit.
- A claim refused for uncommitted files names them. Commit them in the worktree and claim again.
- The submit scope check counts only the task's own changes, not the files it inherited from `main` or the story branch. An edit made on both `main` and the story branch and later reverted on `main` can still be listed as the task's own.
- `main` and the remote change only when the story lands.

Example: tasks A and B both change `x.cs`.

```mermaid
flowchart LR
  A[A approved] -->|suite passes| S[(story branch)]
  B[B approved] -->|conflict in x.cs| R[B back to backlog]
  R -->|dev claims B| M[x.cs marked in B's worktree]
  M -->|resolve, commit, submit, approve| S
```

An approval, a `submitted-light` submit and a claim that merges older finished tasks each last as long as a full test run, plus the wait for another merge of the same story. A client may give up first:

| What was lost | Do |
|---|---|
| A claim | Claim the same task again. It finds the merge done, or repeats it. |
| An approval or submit, task still in `merging` | Submit `merge-retried` (dev, code reviewer or human). A merge already made is recorded without a second test run. |
| `merge-retried` refused `plan-pending` | The merge is still running: wait. Otherwise it was interrupted: an operator [recovers the plan](#recover-a-crashed-plan), then submit `merge-retried` again. |

## Recover a crashed plan

A submit that touches several items is logged, then applied. A crash mid-apply leaves the plan open. Writes to any item it covers are refused with `plan-pending` (the message names the plan id) until an operator clears it. A restart does not clear it. Use the operator connection ([day-to-day](#day-to-day)) or the `aw` verbs:

| I want | Tool | `aw` verb |
|---|---|---|
| See open plans | `list_pending_plans()` | `aw plans` |
| Finish or undo every crashed plan | `resume_plans()` | `aw resume-plans` |
| Finish or undo one plan | `resolve_plan(planId, adopt\|discard)` | `aw resolve-plan <id> adopt\|discard` |

- `adopt` finishes the plan, or rolls it back if it cannot finish. `discard` undoes every change and removes created items.
- A plan whose lease is still held (`live: true`) is skipped as `plan-live`. Wait for the lease TTL and retry.
- A call cancelled while its `after` commands run also leaves the plan open. Adopting it runs those commands again but does not submit the move a `fire` step would have made. In the sample workflow, submit `merge-retried` after adopting.
- A plan whose commands run longer than 30 seconds can show `live: false` while it is still running. Check that the run has ended before you resolve it, and do not `discard` a merge that may still be running. An adopt can last as long as the commands, for a merge a full test run.
- A plan that cannot be rolled back reports `unresolved` with the reason and stays listed.
- Never delete plan-log files by hand. Agent connections cannot reach these tools: an agent refused `plan-pending` tells an operator.

## Troubleshooting by message

Search for the text you see. A server that does not start prints it to stderr: look in your AI tool's MCP log.

| Symptom (exact text) | Cause | Fix |
|---|---|---|
| `is not on PATH` | `aw setup` cannot find the `aw` command. Nothing was written. | Install `aw` ([server](#2-server)), put the dotnet tools folder on PATH, open a new terminal and re-run setup. |
| `env file not found:` | The `--env-file` path does not exist from the folder the server started in. | Use the absolute path to `.agentworkflow/local.env`, or re-run `aw setup`. |
| `does not exist. Create it, or point Root at an existing folder.` | `Store__File__Root` names a missing folder, for example after the project moved. | Re-run `aw setup`, or create the folder. |
| `cannot read schema` | The workflow names a schema file that is not beside it, or is not readable JSON. | Copy the schema to the path in the message, relative to the workflow file. |
| `Token expired at` | The agent's token is past its lifetime. | [Mint a fresh one](#minting-identity-tokens) and give it to the agent. |
| `Token not recognised (bad signature` | The token was signed with another key than the one the server verifies with, for example another project's. | Mint it with this project's `--env-file`. After changing keys, restart the server. |
| `is not valid:` | The server was started with an `Identity__Credential` it cannot accept, usually an expired one. The rest of the line says why. | Mint a fresh credential, replace it in that server's `env` and restart. |
| `and no signing key` | An `aw` verb was given a role but cannot sign a token for it. The rest of the line says why. | Run it where the private key is, or pass `Identity:Credential`. |
| `no console for the signing key passphrase` | The command needs the passphrase and there is no terminal to ask on. | Run it from a terminal. For CI see [headless runs](configuration.md#isolation). |
| `wrong passphrase or damaged key file` | The private key could not be decrypted. | Retype the passphrase. If it is lost, delete the key pair and re-run `aw setup`; old tokens stop working. |
| `No ready task for role` | Nothing is in a state this role can claim. The message lists why. | Create an item, or wait for the role before it. |
| `stale-token` | The item changed between the read and the write, so nothing was written. | Read the item again and retry. Do not edit item files by hand while agents run. |

## Troubleshooting

Every violation code with its cause and fix: [tool reference: violation codes](tool-reference.md#violation-codes). A server that never starts: [configuration](configuration.md#settings).

[File-scope hook](#optional-hooks) problems:

| Symptom | Cause | Fix |
|---|---|---|
| On Windows the file-scope guard does not block edits outside the item's scope. | The hook entry runs `aw` by name. A Windows tool install writes only `aw.cmd`, and Git Bash has no PATHEXT, so the command is not found and Claude Code lets the edit through. | Re-run `aw setup`, which rewrites a hook entry of a shipped shape in `.claude/settings.json`. If it warns that the entry is not recognised, or for an entry in another file, replace the `PreToolUse` command with the one in `samples/claude-code/settings.json`, keeping your environment settings. |
| The guard does not block and the hook shell is PowerShell. | The hook command is written for bash. PowerShell does not parse it and exits 1, which does not block. | Install Git for Windows so hooks run in Git Bash. |
| An edit goes through after a slow hook run. | A run longer than the hook `timeout` is cancelled by Claude Code, which lets the edit through. `Hook:Timeout` limits only the scope check, not the start of `aw`. | Raise the hook `timeout` (the sample uses 30 seconds) well above `Hook:Timeout`. This narrows the gap and does not close it. |

Setup never writes `.claude/settings.local.json`: replace a hook entry there by hand.

## Safety

- Never edit item files or notes by hand while agents run. If you must, expect `stale-token` for in-flight writes. Agents must never edit them (the sample `settings.json` denies it).
- Every write is token-checked, and a stale token writes nothing.
- A multi-item submit is planned in memory, logged, then applied. A crash leaves the plan open until recovery ([recover a crashed plan](#recover-a-crashed-plan)).
- Signing keys stay in env or the env file, never in the workflow YAML.

## Uninstall

1. Close your AI tool, the dashboard and any `aw run`.
2. Remove any [hooks](#optional-hooks) first. The file-scope hook blocks every edit once `aw` is gone.
3. Remove the command: `dotnet tool uninstall --global AgentWorkflow.Cli`. For release binaries, delete the `aw` file and the `AgentWorkflow.Mcp` file.
4. In each project, remove what `aw setup` wrote (table below).
5. Delete the project's `.private.pem` and `.public.pem` files in `~/.agentworkflow/keys/` (or your `--keys-dir`). With no project left, delete `~/.agentworkflow/`.

**The file store keeps your work items in `.agentworkflow/items/`, or in the folder `Store__File__Root` names in `.agentworkflow/local.env` (`aw setup --store-root`). Copy that folder elsewhere first if you want them.**

| Where | Remove |
|---|---|
| `.agentworkflow/` | The folder. Also its line in `.gitignore`. |
| `.mcp.json`, `.cursor/mcp.json`, `.vscode/mcp.json`, or the config you copied into | The `workflow` and `workflow-operator` entries. |
| `.vscode/tasks.json` | The `Workflow dashboard` task. |
| `AGENTS.md` | The block from `<!-- agentworkflow:begin -->` to `<!-- agentworkflow:end -->`. |
| `CLAUDE.md` | The `@.claude/agentworkflow.md` line. |
| `.claude/agentworkflow.md`, `.claude/agentworkflow/`, `.agents/agentworkflow/` | The file and folders. |
| `.claude/skills/`, `.agents/skills/` | `act-as`, `author-workflow`, `configure-role`, `design`, `mint-role-tokens`. |
| `.claude/settings.json` | The `permissions.deny` rules naming the key folder, `mint` or `mint-token`. |
| `workflows/` | The workflow and `schemas/` files, unless you keep them. |

An Obsidian vault keeps its notes. Downloaded packages stay in the NuGet cache (`dotnet nuget locals global-packages --list` shows it; the folders are `agentworkflow.*`).
