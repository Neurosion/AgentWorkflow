# CLI reference

`aw` is the command from the `AgentWorkflow.Cli` package: `dotnet tool install --global AgentWorkflow.Cli --prerelease`. The MCP server is the separate `AgentWorkflow.Mcp` package.

- Tool verbs (`list`, `claim`, `submit`, ...) run inside the `aw` process and need no server. `run` and `setup` name the server package, for the agents they start.
- `aw help` prints the usage below. `run`, `mint-token`, `setup` and `hook` print only their own part with `--help`.
- More: [getting started](getting-started.md), [user guide](user-guide.md#minting-identity-tokens), [glossary](glossary.md).

The block below is generated from each command's own usage text. Do not edit it: run `AW_REGEN_DOCS=1 dotnet test` to rewrite it; a test fails when it drifts.

<!-- BEGIN GENERATED: cli-usage (rewrite: AW_REGEN_DOCS=1 dotnet test) -->

### `run`

```text
usage: run [--workflow <id>] [--dry-run] [--env-file <path>] [--private-key <path> | --keys-dir <dir>]
           [--item <id>]... [--type <type>]... [--priority-at-most <n>] [--max-launches <n>] [--max-tokens <n>]
           [--prompt-var-<name> <value>]...
  --workflow  registered workflow id (default "default")
  --dry-run   read-only scan: lists what would start and why the rest cannot; claims, mints and writes nothing, and runs no command (a `before` veto is not seen)
  --env-file  KEY=VALUE file with the settings below; also handed to each agent's own server
  --item      only start this item; repeat for several (Run:Filter:Items:<n>)
  --type      only start items of this type; repeat for several (Run:Filter:Types:<n>)
  --priority-at-most  only start items whose priority number is <= n; lower number = sooner; a child uses its top-level
              parent's priority; an item with no priority is not started (Run:Filter:PriorityAtMost)
  --max-launches  start at most n agents in this run, retries included (Run:MaxLaunches)
  --max-tokens  soft run-wide token cap: no new agent starts once finished agents used n tokens; running agents
              are not stopped, so the total can overshoot (Run:MaxTotalTokens). Counts cli agents only: acp
              reports context in use, not usage.
  --prompt-var-<name>  value for {<name>} in the prompt template; beats Run:Prompt:Variables:<name> and wins over
              a built-in of the same name (Run:Prompt:Variables:<name>)
filters combine with AND and apply to --dry-run too. A cap that withheld a start is named in the summary.
config (Run:*; env form Run__Agents__dev__Command):
  Agents:<name>:{Kind(cli|acp),Command,Args}   how to start an agent
  Roles:<role>:{Agent,MaxConcurrent,Limits}     which agent works a role; unmapped roles start nothing
  Roles:<role>:Prompt:Template                  that role's prompt template; overrides Prompt:Template
  Roles:<role>:Prompt:TemplateFile              file holding that role's template; not with Template at the same level
  Prompt:TemplateFile                           file holding the template, read once at start; relative to the working
                                                directory; unreadable or empty is refused
  Prompt:Variables:<name>                       user value for {<name>}; overlays the built-ins, user wins a clash
  MaxConcurrent                                 agents at once, all roles (default 1)
  Limits:{WallClock,MaxTurns,MaxTokens}         per agent; Roles:<role>:Limits override field by field
  Retry:Max                                     total launches per item without progress, then it escalates (default 2)
  ResumeCounters                                rebuild attempt counters from the run log on start (default false)
  Heartbeat:Fraction, Escalation:Trigger, Prompt:Template, Stop:File, Log:Path
  Env:Allow:<n>, Server:Command, Server:Args    extra inherited variables; how the agent's own server starts
token caps differ by kind: cli counts input + output + cache-creation tokens (not cache reads); acp reports the
  context in use. acp reports no turns, so MaxTurns is only enforced for cli.
prompt placeholders: {item} {type} {role} {stage} {context} {feedback} {part:<name>} {field:<name>} {<variable>}.
  A missing part or field fills in "(part '<name>' not available)" or nothing; any other unknown {x} stays as written.
stop: Ctrl+C, or create the file named by Run:Stop:File.
```

### `dashboard`

```text
usage: dashboard [--env-file <path>] [--port 5050] [--role human] [--open]
```

### `tools / call / verbs / mint`

```text
usage: tools
       call <tool> [--param value ...]
       <verb> [item] [--param value ...]      verbs: list, get, context, claim, submit, assign, create, workflow, summary
  --env-file <path> | AW_ENV_FILE   config, as in the MCP host entry; repeat --env-file to layer files, later ones override earlier ones
  --Identity:<Name> <value>   identity setting (Credential, Workflow, Role, Actor, Item); also Identity__<Name> env vars or lines in the env file
      Credential: a token to run as; a setting must equal the claim the token carries, and fills a claim it leaves open
      no Credential: a token is signed in process from the settings with your private key
  mint <role>[,<role>...] [--actor <n>] [--workflow <id>] [--format env]   sign tokens with your private key; env prints Identity__Credential=<token> for --env-file
  --param @file | @-   read the value from a file or stdin (e.g. submit ITEM --output @out.json)
```

### `mint-token`

```text
usage: mint-token --workflow <id> [--role <role> [--item <id>]] [--actor <actor>] [--env-file <path>] [--private-key <path> | --keys-dir <dir>]
       mint-token --workflow <id> --roles <a,b,c> [--actor <prefix>] [--env-file <path>] [--private-key <path> | --keys-dir <dir>]
  --workflow  id of a registered workflow (Workflows:<id>:Path)
  --role      one role; prints the token
  --roles     comma list; prints JSON role -> token, each actor <actor>-<role>
  --actor     lease identity; defaults to the role
  --item      work item the token is for; needs --role (not --roles); carried, not yet enforced
  --private-key  es256 private key file; default: next to the public key in --env-file (error if missing), else, with no public key, <keys-dir>/<workflow>.private.pem
  --keys-dir  directory of key files (default ~/.agentworkflow/keys)
  --env-file  KEY=VALUE file read for the settings below (setup writes .agentworkflow/local.env); overrides real env vars for every key it defines; command-line options still win
The private key is passphrase-encrypted: mint-token asks for the passphrase on the console (no echo). Without a console it refuses; for CI set Session__Passphrase__From to env or file (opt-in; a warning is printed).
env: Session__PrivateKeyPath (optional override of the private key file; the server never holds it)
     Session__Passphrase__From (prompt, env or file; default prompt), Session__Passphrase__Env (variable name, default AW_SIGNING_PASSPHRASE), Session__Passphrase__File (owner-only file, first line)
     Session__Lifetime (token lifetime, default 1.00:00:00 = one day; e.g. 08:00:00)
```

### `improve`

```text
usage: improve detect [--format text|json] [--env-file <path>]
       improve intake [--format text|json] [--env-file <path>]
       improve verify --item <id> [--format text|json] [--env-file <path>]
  detect  report bounces, escalations, loops and time in state per item; exit 1 when a threshold is crossed
  intake  group open flags by signature; at the threshold file one improvement per signature and resolve its flags
  verify  count recurrences of an applied improvement signature; exit 4 while its window is open, 1 on regression
  --item  improvement to verify (verify only)
  --format  text (default) or json
  exit: 0 ok, 1 findings, 2 usage or configuration, 3 store failure, 4 not ready, 130 interrupted
settings: the Improve section (Improve:Role, Improve:Actor, Improve:Detect, Improve:Intake, Improve:Verify, Improve:Thresholds); see docs/configuration.md
```

### `validate-workflow`

```text
usage: validate-workflow --file <workflow.yaml> [--commands <catalog.yaml>] [--repo-root <abs path>] [--Store:Kind <kind>]
```

### `diagram`

```text
usage: diagram --file <workflow.yaml> [--type <type>] [--detail summary|full] [--layout grouped|split] [--commands <catalog.yaml>] [--repo-root <abs path>]
```

### `export-workflow`

```text
usage: export-workflow --file <workflow.yaml> [--out <file.json>] [--commands <catalog.yaml>] [--repo-root <abs path>]
```

### `view`

```text
usage: view --file <workflow.yaml> [--commands <catalog.yaml>] [--repo-root <abs path>] [--no-open]
```

### `setup`

```text
usage: setup [--dir <project>] [--client claude,cursor,vscode,generic] [--store file|obsidian] [--store-root <abs dir>]
             [--workflow <path>] [--preset <name>] [--list-presets] [--id-prefix <P>] [--commands <catalog.yaml>] [--repo-root <abs dir>]
             [--keys-dir <dir>] [--key-name <name>] [--obsidian-command <cmd>] [--notes-folder <name>]
             [--plan-log <dir>] [--source <nuget feed>] [--encrypt-key]
  --dir       project to wire (default the current directory)
  --client    comma list of AI tools to wire; default: detected from .claude/CLAUDE.md/.mcp.json, .cursor, .vscode, else generic
  --store     file (default; notes under <dir>/.agentworkflow/items) or obsidian
  --store-root  file store folder (Store:File:Root)
  --workflow  workflow definition (default workflows/default.workflow.yaml); an explicit path that does not exist fails unless --preset is given
  --preset    workflow to write when none exists at the workflow path: a name from --list-presets (default: the first); an existing workflow is kept, and so is any existing file the same as the preset's; a differing one is an error and nothing is written
  --list-presets  print the preset names and descriptions, write nothing
  --id-prefix work-item ID prefix written into roots that have none; asked on an interactive terminal when omitted
  --commands  command catalog (Commands:Path)
  --repo-root repository root for {repo}/{worktree} commands (Worktree:RepoRoot)
  --keys-dir  where the ES256 key pair lives (default ~/.agentworkflow/keys); refused inside the project
  --key-name  key file name (a plain file name); default: kept from an earlier run, else the project folder's name
  --obsidian-command  Obsidian CLI command (default obsidian); with --store obsidian
  --notes-folder  Obsidian folder for work items (default "work-items"); with --store obsidian
  --plan-log  folder for the plan log (default <dir>/.agentworkflow/plans); with --store obsidian
  --source    NuGet feed added to the server args as --add-source; ignored when Run:Server:Command is set
  --encrypt-key  encrypt an existing plaintext private key in place with a passphrase (new keys are always created encrypted)
The private key is passphrase-encrypted and setup asks for the passphrase on the console. Without a console set Session__Passphrase__From to env or file (opt-in).
Setup warns when agents share your OS account (Run:Isolation same-account, the default) or the key is plaintext or readable by others; declare Run:Isolation sandbox once agents run in their own sandbox.
writes .agentworkflow/local.env (every server setting, gitignored), the key pair, each tool's MCP entry, agent block, docs and skills.
Re-runnable: files setup owns are overwritten, JSON files are merged, an existing key pair is kept.
For Claude Code, when the workflow gives a type a `file-scope:` part, adds the fail-closed file-scope hook to .claude/settings.json if it has no file-scope entry,
and points the --env-file of an entry with a literal path at this project's local.env; the hook reads AGENT_ROLE and AGENT_ACTOR from the agent's environment.
A workflow without file scope gets no hook: it would block every edit. Setup lists the file-scope entries it finds as `guards:` lines.
A client JSON file that is not a JSON object or has a duplicate key, or a hooks value of the wrong shape, stops setup with nothing written.
An existing fail-open file-scope hook entry of a shipped shape in .claude/settings.json is rewritten to the fail-closed command; any other scope entry that is not fail-closed is kept with a warning.
Refuses to run when the aw command is not on PATH: the hook entries run it by name, and a missing command means the hooks do not run.
On Windows it also refuses when no PATH folder holds aw, aw.exe or aw.cmd: the hook shell (Git Bash) ignores PATHEXT.
```

### `hook`

```text
usage: hook pre-tool-use --role <role> --actor <actor> [--workflow-id <id>] [--env-file <path>]
       hook post-tool-use [--threshold <n>] [--state-dir <dir>]
  pre-tool-use   reads a PreToolUse JSON document on stdin; exit 2 blocks the edit (no live lease on a file-scoped item,
              several, or a path outside the scope or repo), any failure blocks; exit 0 allows. Checks tool_input.file_path and
              tool_input.notebook_path; an input naming both checks both
  --role, --actor  identity of the editing session (no token: this is a per-process check); a blank value blocks the edit, naming AGENT_ROLE or AGENT_ACTOR
  --workflow-id  registered workflow to check against (default "default")
  --env-file  KEY=VALUE file with the server settings, as for the server
  pre-tool-use never prints this usage: a help word after it is checked like any argument; use `hook --help`
  post-tool-use  reads a PostToolUse JSON document on stdin; the n-th run of the same shell command in a session exits 2 with a nudge; advisory, any failure exits 0
  --threshold  n-th run that nudges (default 3, at least 2)
  --state-dir  where per-session counts are kept (default <temp>/agentworkflow-hook)
Only exit 2 blocks or nudges in Claude Code; keep the client's hook timeout above Hook:Timeout.
```

### Tool verbs

Each verb is a short name for one tool; `call <tool>` reaches any tool.

| Verb | Tool |
|---|---|
| `list` | `query_work_items` |
| `get` | `get_item` |
| `context` | `get_context` |
| `claim` | `claim_next` |
| `submit` | `submit` |
| `assign` | `assign` |
| `create` | `create_item` |
| `workflow` | `get_workflow` |
| `summary` | `workflow_summary` |
| `plans` | `list_pending_plans` |
| `resolve-plan` | `resolve_plan` |
| `resume-plans` | `resume_plans` |

<!-- END GENERATED: cli-usage -->

## Behavior the usage text omits

- `run`: the credential is never written to the run log. Transcript lines replace it with `[redacted]` before they reach disk. Stopping (Ctrl+C or `Run:Stop:File`) kills each running agent as a process tree.
- `dashboard`: loopback only. The one write, `POST /api/act`, needs the `X-Dashboard: 1` header and, when an `Origin` is sent, a loopback origin on the dashboard's port. Other non-GET requests and a `Host` that is not loopback are refused. A busy port moves to the next free one. A second `dashboard` on the same `--env-file` waits up to 5 s for the running one to answer, then prints `Dashboard already running on <url>` and opens that one. A listener that accepts but does not answer within 5 s is not treated as the dashboard.
- `view`: loopback only, `GET` only; it returns the viewer and the one exported workflow and nothing else. `view` checks that the definition loads, not the store layout, so it does not print the layout warnings `validate-workflow --Store:Kind <kind>` adds. It takes the first free port from 5150 (20 tried), writes no files and stops on Ctrl+C. Result codes: [view exit codes](#view-exit-codes).
- `improve`: a flag's `signature` is normalised before grouping and verifying: Unicode NFC, each `|` field trimmed, whitespace collapsed, lower case.
- Tool verbs: `--param @-` reads stdin as UTF-8, skips a leading UTF-8 BOM and exits 2 on invalid bytes, UTF-16 and UTF-32 BOMs included.
- `setup`: for a tool without an import syntax, the agent block sits between `<!-- agentworkflow:begin -->` and `<!-- agentworkflow:end -->` in the instructions file and is replaced in place on re-run. A schema file with different content aborts with exit 1, every path listed and nothing written.

## Tool verb exit codes

Apply to `tools`, `call`, the verbs above and `mint`. `improve` and `hook` have their own codes (in their usage). Example: [the loop in bash and PowerShell](user-guide.md#the-loop-in-bash-and-powershell).

| Exit | Meaning | Causes |
|---|---|---|
| 0 | ok | The tool's JSON is on stdout. |
| 1 | refused | A violation not listed below (lease held by another actor, move the role may not make, missing required argument); `internal-error`. |
| 2 | usage or configuration | Unknown command or tool. Unknown option or unreadable value (bad JSON, missing `@file`, stdin not UTF-8). No credential, or a malformed, expired or foreign token. Startup failure such as a missing env file or signing key. Any `mint` failure. |
| 3 | store failure | `store-unavailable`, `store-busy`, or an I/O, timeout or access error while the tool runs. Try again later. |

- Every non-zero exit leaves stdout empty. The violation JSON or an error line is on stderr.
- A reply with several violations takes the highest code.

## view exit codes

`view` has its own codes. A usage mistake returns 1, the same as any other error.

| Exit | Meaning | Causes |
|---|---|---|
| 0 | stopped | The viewer was running and you stopped it with Ctrl+C. |
| 1 | error | Usage mistake (`--file` missing or blank), file not found, invalid definition, `--commands` catalog that cannot be read, no free port in 5150-5169, or an unexpected failure. The reason is on stderr. |
