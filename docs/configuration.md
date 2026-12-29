# Configuration reference

Every setting of the server and of the `aw` commands. Setup steps: [user guide](user-guide.md#setup). Words: [glossary](glossary.md).

## Settings

Sources, later wins:

| Order | Source |
|---|---|
| 1 | `appsettings.json` next to the binary. Never the working directory: a planted file there could redirect the store and leak the key. |
| 2 | The `--env-file <path>` file ([env file](#env-file)). |
| 3 | Environment variables, where `__` stands for `:` (`Store:Kind` is `Store__Kind`). |
| 4 | Command line. |

Startup fails (exit 1, message on stderr, nothing served) on invalid options or an empty or malformed `Workflows:` registry. A bad token fails just that call.

### Workflow and tools

| Key | Env var | Notes |
|---|---|---|
| `Workflows:<id>:Path` | `Workflows__<id>__Path` | Definition YAML for workflow id `<id>`. A token names which id it is for. Relative to the working directory; use an absolute path. Exactly one id: the server serves that one workflow. |
| `Server:Profile` | `Server__Profile` | Tool surface: `agent` (default, the nine working tools) or `operator` (`workflow_summary`, `check_relations`, `get_role_tools`, `list_pending_plans`, `resolve_plan`, `resume_plans`). Any other value fails server start or the `aw` verb. |
| `Reporting:MaxItems` | `Reporting__MaxItems` | Store-wide scan cap of `workflow_summary` and `check_relations`. Default 1000. |
| `Hook:Timeout` | `Hook__Timeout` | Budget of the hook verb. Default 10s. Must be positive. |

- `Server:Profile` is read by the verbs too (`list`, `get`, `summary`, ...), so `summary` needs `operator`. `hook`, `run` and `dashboard` serve no tools and ignore it.
- Operator tools need a token whose role is in the workflow's `operators:` list (absent: roles holding no claim). See [tool reference](tool-reference.md#two-launch-profiles).

### Tokens and keys

| Key | Env var | Notes |
|---|---|---|
| `Session:PublicKeyPath` | `Session__PublicKeyPath` | PEM `PUBLIC KEY` (SPKI, P-256) the server verifies tokens with. All a server needs. A private key here fails startup. |
| `Session:PrivateKeyPath` | `Session__PrivateKeyPath` | Optional override: PEM `PRIVATE KEY` (PKCS#8, or `EC PRIVATE KEY`) that `mint-token` signs with. Minters only; the server never reads it. Path only, never key material. |
| `Session:Lifetime` | `Session__Lifetime` | Token lifetime when minting. Default `1.00:00:00` (1 day; format `d.hh:mm:ss`). For a connection credential this is the lease. |
| `Session:Passphrase:From` | `Session__Passphrase__From` | Where the signing key passphrase comes from: `prompt` (default; asks on the console, no echo), `env` or `file`. |
| `Session:Passphrase:Env` | `Session__Passphrase__Env` | Environment variable read when `From` is `env`. Default `AW_SIGNING_PASSPHRASE`. |
| `Session:Passphrase:File` | `Session__Passphrase__File` | File read when `From` is `file`; required then. Must be owner-only: a file other accounts can read is refused. |

How `mint-token` finds the private key, in order:

1. `--private-key <file>`.
2. The `<name>.private.pem` next to the recorded public key. When it is missing: an error naming that path, never another project's key.
3. With no public key configured: `<keys-dir>/<workflow>.private.pem` (`--keys-dir`, default `~/.agentworkflow/keys`).

`setup` does not write `Session:PrivateKeyPath`. A private key that is not the pair of the configured public key is refused.

`env` and `file` for the passphrase are the unattended opt-in for CI. Each warns on every use, because same-account agents may read the passphrase. They apply to `mint-token`, `setup --encrypt-key` and the tool verbs.

### Identity settings

| Key | Env var | Notes |
|---|---|---|
| `Identity:Mode` | `Identity__Mode` | `auto` (default), `connection` or `argument`. `auto` means connection when `Identity:Credential` is set, else argument. See [identity](#identity). |
| `Identity:Credential` | `Identity__Credential` | Connection mode: one token for this server process; every call runs as its role and actor. Set it in the per-agent MCP config `env`, never in a shared file. |
| `Identity:Workflow`, `Identity:Role`, `Identity:Actor`, `Identity:Item` | `Identity__Workflow` and so on | Claims for the `aw` verbs. The server ignores them. |

- Claims merge with the credential's claims. A setting that differs from a claim the credential fixes is an error.
- With no credential, `aw` signs a token from the claims with your private key.
- `Identity:Expires` is the credential's expiry, filled from the credential. Do not set it.

### Store

| Key | Env var | Notes |
|---|---|---|
| `Store:Kind` | `Store__Kind` | `file` (default) or `obsidian`. See [work-item store](#work-item-store). |
| `Store:File:Root` | `Store__File__Root` | File store folder. Absolute, must exist. No default. |
| `Store:File:NotesFolder` | `Store__File__NotesFolder` | Folder under Root holding the items. Relative. Default empty: items sit directly in Root. |
| `Store:File:TempFolder` | `Store__File__TempFolder` | Folder under Root for the plan log (`plans/`). Relative. Default `.agentworkflow`. |
| `Store:Obsidian:Folder` | `Store__Obsidian__Folder` | Vault-relative folder holding the notes. Default `work-items`. |
| `Store:Obsidian:Command` | `Store__Obsidian__Command` | The Obsidian console CLI. Default `obsidian`. Must resolve on `PATH` to the console CLI and not the GUI app ([details](#work-item-store)). |
| `Store:Obsidian:Vault` | `Store__Obsidian__Vault` | Vault name. When set, every CLI call passes `vault=<name>`. Unset: the CLI's active vault. |
| `Store:Obsidian:ListBatchSize` | `Store__Obsidian__ListBatchSize` | Notes one CLI call reads when listing the folder. Default 100. Must be positive. Lower it if listing fails with `obsidian-no-output`. |
| `Store:Obsidian:TimeoutSeconds` | `Store__Obsidian__TimeoutSeconds` | Seconds one CLI call may run before it is killed (`obsidian-unavailable`). Default 30. Must be positive. |
| `Store:Obsidian:TraceEvalDir` | `Store__Obsidian__TraceEvalDir` | Debug aid. Default unset: each script is also written to a file in this folder. Scripts hold item text, so keep it private. |
| `Store:Obsidian:ScriptDir` | `Store__Obsidian__ScriptDir` | Absolute folder for the loader file of a long script. When unset: `~/.agentworkflow/obsidian-eval` (created owner-only on Unix; an existing folder keeps its mode). The Obsidian app must be able to read it. A sandboxed Obsidian (Flatpak, snap) may need another folder. |
| `Engine:PlanLogPath` | `Engine__PlanLogPath` | Folder for the plan log. The file store defaults to `<Root>/<TempFolder>/plans`. The Obsidian store has no default, so startup fails without it (`setup` sets it). |

### Retries and circuit breaker (`Engine:Retry:*`)

| Key | Default | Meaning |
|---|---|---|
| `RetryCount` | 5 | Retries of a move that loses a write race. 0 means one attempt. |
| `BaseDelay` | `00:00:00.010` | First delay; doubles per retry. |
| `MaxDelay` | `00:00:02` | Longest delay. |
| `Jitter` | true | Random spread of the delays. |
| `BreakerFailureRatio` | 0.5 | Share of failures that opens the breaker. |
| `BreakerMinimumThroughput` | 10 | Calls needed before the breaker may open. |
| `BreakerSamplingDuration` | `00:00:30` | Window the ratio is measured over. |
| `BreakerBreakDuration` | `00:00:15` | How long the breaker stays open. |

Env form: `Engine__Retry__RetryCount` and so on.

- The same settings govern store reads. An item read or a listing that throws a transient fault (a failed Obsidian listing, an IO or HTTP error, a timeout) is retried with backoff. Repeated faults open a read breaker that fails reads fast with `circuit-open` until it half-opens.
- Writes, creates, id counters and leases are never retried.

### Logs and telemetry

| Key | Env var | Notes |
|---|---|---|
| `CallLog:Enabled` | `CallLog__Enabled` | JSONL call and move log. Default `true`. |
| `CallLog:Path` | `CallLog__Path` | Log folder. Default `.agentworkflow/events` (working-directory relative). Moves go in `transitions/` beneath it. Must not be empty while enabled. |
| `CallLog:RetentionDays` | `CallLog__RetentionDays` | Whole days of log files kept. Default 30. 0 or less keeps all. |
| `Telemetry:SnapshotSeconds` | `Telemetry__SnapshotSeconds` | Seconds between store snapshots that feed the gauges. Default 480 (gauges up to 8 minutes stale). 0 turns it off. Only while exporting. |
| `Telemetry:InactiveRetentionHours` | `Telemetry__InactiveRetentionHours` | How long a finished or waiting item keeps reporting inactive. Default 26. At least 25. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` and the other standard `OTEL_*` variables | same | OTLP export; see [telemetry](#telemetry). |

Each snapshot lists the whole store, per server. On the Obsidian store that is one CLI call per `Store:Obsidian:ListBatchSize` notes (8 at about 780 notes), all on the vault's shared CLI gate. At 480 s that stays near one call a minute.

### Commands and worktrees

| Key | Env var | Notes |
|---|---|---|
| `Commands:Path` | `Commands__Path` | YAML command catalog: the allowlist of commands a workflow `before` or `after` may name. Unset means no commands. An invalid file fails startup with YAML paths. Read once at startup: restart to apply edits. Format: the header of `samples/commands.yaml`. |
| `Worktree:RepoRoot` | `Worktree__RepoRoot` | Absolute repo path. The server starts without it; a command using `{repo}`, `{branch}` or `{worktree}` then fails when it runs (`which has no value here`). |
| `Worktree:BranchPattern` | `Worktree__BranchPattern` | Default `task/{id}`. Must contain `{id}`. |
| `Worktree:PathPattern` | `Worktree__PathPattern` | Default `agents/worktrees/{id}`. Repo-relative. |

A command has side effects unless it sets `read-only: true`. Dry runs and claim previews skip side-effecting `before` commands and warn.

## Identity

Who a call acts as. Two sources; one per server process.

| Mode | Where the identity comes from | Use it when |
|---|---|---|
| Connection | `Identity:Credential` in the server's environment. | The host starts one server per agent. |
| Argument | The `token` argument of every call. | One server serves several agents. |

The `aw` verbs read the same `Identity:*` settings ([below](#aw-verbs)).

### Connection

The launcher mints one credential per agent and starts that agent's own server with it.

- Tools list no `token` argument; agents never see or pass one. A stray `token` argument is ignored, and the call log flags it (`strayIdentity`).
- Startup refuses a missing, invalid or expired credential: exit 1, message on stderr, so the host reports a failed MCP server. The credential is never echoed.
- The credential's expiry is the lease. Past it every call fails with `invalid-token` (`Credential expired; lease over ...`). Restart the server with a fresh credential.
- Needs a host that starts one server per agent (for example `claude -p` with `--mcp-config`). Subagents sharing one server share its identity: use argument mode there.

Per-agent MCP config for `claude -p`:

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
        "--env-file",
        "/abs/project/.agentworkflow/local.env"
      ],
      "env": {
        "Identity__Credential": "<mint-token --role dev --actor dev-1 output>"
      }
    }
  }
}
```

```sh
claude -p "<task>" --mcp-config <private-dir>/dev-1.mcp.json --strict-mcp-config
```

- The MCP `env` block reaches only the server child, not the agent's shell.
- Write the file where only you can read it. Delete it once the server is up.

### Argument

Every call carries its own token in the `token` argument, and tools list it as required. The orchestrator that mints and hands out tokens is trusted.

### `aw` verbs

`aw list`, `aw claim` and the other verbs take the same `Identity:*` settings, from `--Identity:Role human` style options, env vars or the `--env-file`.

| Case | Result |
|---|---|
| A setting equals a claim the credential fixes | Fine. |
| A setting fills a claim the credential leaves open | Kept. |
| A setting differs from a claim the credential fixes | Fails: `Identity:Role is 'human' but the credential already fixes role 'dev'; it cannot be overridden`. |
| No credential | `aw` signs a token from the settings in process with your private key. |
| No credential and no key | Fails: `no Identity:Credential and no signing key`. |

`aw mint <role> --format env` prints `Identity__Credential=<token>` for an env file.

### Trust

- Tokens are ES256 only. The server verifies with a P-256 public key and refuses every other algorithm.
- Whoever holds the private key (`<project>.private.pem`) can mint any role. The server holds only the public key, so nothing in its config or memory can mint.
- `setup` puts the pair in `~/.agentworkflow/keys/`, named after the project. The private key is owner-only (ACL on Windows, `0600` elsewhere).
  - `--key-name` changes the name (a plain file name). A re-run keeps the recorded name.
  - A folder-derived name that meets an existing key warns.
  - `--keys-dir` inside the project is refused.

Agents run as your OS user unless you pair them with your own sandbox, and a same-user shell can read the encrypted key file. Full list: [residual risks](#isolation).

## Isolation

What aw does and what it leaves to you. aw builds no sandbox and detects none. Strong isolation is a container, VM or separate OS account that you set up and pair with `aw run`. `Run:Isolation` records your declaration; aw does not check it.

### What aw does

- **Key at rest.** The private key is stored passphrase-encrypted (PKCS#8).
  - `setup` creates it encrypted and asks for the passphrase on the console.
  - `aw setup --encrypt-key` encrypts an existing plaintext key in place.
  - A plaintext key is refused for signing.
- **Run grant.** `aw run` asks for the passphrase once, signs one run grant with the key and drops the key from memory.
  - Each agent's credential is derived from the grant and only narrows it: one role, one actor, one item, an expiry no later than the grant's (24 hours).
  - The agent's server trusts only the root public key and verifies the chain link by link. An agent token cannot mint another role or item.
- **Session folder per agent.** Each agent gets its own owner-only session directory with its credential and settings.
  - Its environment is an allowlist (`PATH`, `HOME`, `TEMP` and a few more, plus `Run:Env:Allow`).
  - The variable named by `Session:Passphrase:Env` is removed from it. Names starting `Session__Private` or `Identity__`, or holding vault keys, are refused.
  - Settings forwarded to the agent's server skip names containing `ApiKey`, `Secret`, `Private`, `Token`, `Password`, `Credential` or `Passphrase`.
- **Deny rules.** The session's `settings.json` denies `Read(<dir>/**)` and `Edit(<dir>/**)` for the directories of the private key, the public key and the passphrase file, and for the default key directory (Claude Code `permissions.deny`, for example `Read(~/.agentworkflow/keys/**)`). They bind only the host's file tools. A shell command can still read the file where the host does not sandbox it.
- **Warnings.** `setup` and its health check warn when agents share your OS account (`Run:Isolation` `same-account`, the default), naming the key file. With `sandbox` the warning fires only for a plaintext key or one readable by other accounts. A headless passphrase source always warns.

### What stays open without a sandbox

A same-user shell can read the encrypted key file, and the passphrase source if one is configured. Both are only as strong as the passphrase.

### Pair your own sandbox

Goal: the agent's shell cannot read the key directory (`~/.agentworkflow/keys`), the passphrase file or the launcher's environment, and cannot reach the work-item store except through its own server. Then set `Run:Isolation` to `sandbox`.

Rules for both systems:

- Never mount or pass into the sandbox: the key directory, the passphrase file, the launcher's environment (`--env-file` files holding keys, `AW_SIGNING_PASSPHRASE`) or any other agent's session directory.
- The sandbox needs only its agent's session folder, the public key file, the work tree, and the store as far as its own server needs it. The agent's own server starts from the session's `mcp.json` inside the sandbox, so it needs write access to a file store (see residual risk 1).
- Point `Run:Agents:<name>:Command` at a wrapper that starts the agent in the sandbox and forwards the arguments `aw run` appends. The launcher keeps the passphrase prompt, so the sandbox never sees it.
- These steps are your configuration. aw's tests do not exercise a sandbox. After pairing, check from inside it that reading the key file, the passphrase file and the launcher's config fails.

**Session folder.** For every launch `aw run` creates a new folder `aw-agent-<guid>` in the launcher's temp directory (`$TMPDIR` on Linux, `%TEMP%` on Windows). It is owner-only (`0700`, files `0600`; user-only ACL on Windows), holds `mcp.json` and `settings.json`, and is deleted when the agent ends.

- It does not exist before the launch, so it cannot be shared in advance. A default ACL or group on its parent does not reach it.
- The wrapper runs as the launcher. It takes the folder from the `--mcp-config <path>` argument and gives the sandbox account access to that one folder before it switches account.
- Alternative: the wrapper copies `mcp.json` and `settings.json` to a folder the sandbox can read, and rewrites both paths in the arguments.

*Linux.*

1. Create a separate account for agents: `sudo useradd --create-home --shell /bin/bash awagent`. Keep the launcher's key directory owner-only: `chmod 700 ~/.agentworkflow ~/.agentworkflow/keys` (setup already creates the private key `0600`).
2. Give `awagent` read access to the work tree only (ACL or group), not to your home. For the session folder (the parent of the `--mcp-config` argument), run this in the wrapper before `sudo`:

   ```sh
   setfacl -m u:awagent:rx <session folder>
   setfacl -m u:awagent:r <session folder>/mcp.json <session folder>/settings.json
   ```

3. Wrapper script as `Command`, allowed by a `sudoers` line scoped to that command:

   ```sh
   sudo -n -u awagent -- claude "$@"
   ```

   `sudo` resets the environment, so the credential reaches only the server through the session's `mcp.json`.
4. Container alternative: `docker run --rm` with bind mounts of the work tree and the session folder (same paths inside; the wrapper reads the folder from `--mcp-config`). No mount of `~/.agentworkflow`, and no `-e` for the passphrase variable or any key setting.
5. Set `Run:Isolation=sandbox`. Check as `awagent`: `cat ~owner/.agentworkflow/keys/*.private.pem` fails.

*Windows.*

1. Create a standard local account for agents (`net user awagent <password> /add`, not an administrator). The key file written by `setup` carries an ACL for your account only. Confirm with `icacls <key file>` that `awagent`, `Users` and `Everyone` are absent.
2. Grant `awagent` modify rights on the work tree only.
   - Session folder: the wrapper, running as you, grants it per launch with `icacls <session folder> /grant awagent:(OI)(CI)R /T` (the folder is the parent of the `--mcp-config` argument).
   - Start the agent as that account from a wrapper `Command` (for example a script using `runas` with a stored credential, or a scheduled task). Or run it in a VM, Windows Sandbox or a Linux container in WSL 2, with those folders shared and nothing else.
3. The Claude Code deny-rule path syntax for Windows drives (`C:/...`) is unverified. Rely on the account boundary and not the deny rules.
4. Set `Run:Isolation=sandbox`. Check as `awagent`: `type <key file>` returns access denied.

**Headless runs and CI.** A person is present by default: `aw run`, `mint-token`, `setup` and the tool verbs prompt for the passphrase on the console. With no console they refuse, naming `Session:Passphrase:From`. For CI, opt in:

```text
Session__Passphrase__From=env
AW_SIGNING_PASSPHRASE=<per-run random passphrase>
```

Or `Session__Passphrase__Env` naming another variable, or `From=file` with an owner-only file.

- The key stays encrypted on disk.
- Each command that resolves the passphrase this way warns on stderr.
- `aw run` drops that variable from every agent's environment and adds a deny rule for the file's directory to the agent's file tools only (a shell is not bound by it).
- Use it in CI or together with a sandbox. On a shared account any agent that can read the launcher's environment or the file can unlock the key.

**Residual risks.** aw fixes none of these. A sandbox reduces some; for others it does not.

1. File store: an agent that can write the store folder, or start its own server with its own key, bypasses tokens. Any sandbox that runs the agent's server (the usual layout, since the server starts from `mcp.json`) must let it write a file store, so this stays open under such a sandbox.
2. Token theft under one account: another agent's session directory and credential are readable by any same-user process until the session ends. A credential grants its role and item until its expiry.
3. Offline passphrase guessing: a same-user process can copy the encrypted key file and guess the passphrase without limit. Use a long passphrase.
4. Memory read: during a run the launcher holds the run grant's delegation key in memory. A same-user process able to read launcher memory can sign tokens up to the grant's scope and expiry.
5. Headless source: with `From=env` or `file`, a same-user process that reads the launcher's environment or the passphrase file can unlock the key.
6. `Run:Isolation=sandbox` is a declaration. A wrong one silences the same-account warning.
7. The OS keystore (DPAPI, libsecret, Keychain) is not used. The passphrase alone protects the key.

## Env file

`--env-file` takes `KEY=VALUE` lines with env-var names. `#` starts a comment.

```text
# .agentworkflow/local.env
Store__Kind=file
Store__File__Root=/abs/project/.agentworkflow/items
```

- The CLI verbs accept `--env-file` repeated. Later files override earlier ones.
- It overrides real env vars for every key it defines. The command line overrides it.
- A missing file stops startup with `env file not found: <path>`.
- A relative path resolves against the server's working folder, which tools set differently. Use an absolute path or the tool's workspace variable.
- To use an `env` block in your tool's MCP config instead, put the same keys there. Keep secrets and credentials out of committed files.

## Run (`aw run`)

Settings for the `aw run` command ([user guide](user-guide.md#run-agents-against-ready-work)). The server never reads them. Same sources and `__` env form as above (`Run__Retry__Max=3`). The launcher also needs `Session:PrivateKeyPath` (see [Identity](#identity)).

| Key | Meaning |
|---|---|
| `Run:Agents:<name>:Kind` | `cli` (`claude -p --output-format stream-json`) or `acp` (Agent Client Protocol over stdio). Anything else is refused at startup. |
| `Run:Agents:<name>:Command`, `Args:<n>` | Executable and fixed arguments. For `cli` the launcher appends its own flags (`-p`, `--mcp-config`, `--settings`, `--max-turns`). |
| `Run:Roles:<role>:Agent` | Which agent works a role. A role with ready work and no mapping starts nothing; the run names it. |
| `Run:Roles:<role>:MaxConcurrent`, `Run:MaxConcurrent` | Agents at once per role and in total. Both at least 1. Default total 1. |
| `Run:Limits:{WallClock,MaxTurns,MaxTokens}` | Per-agent caps. `Run:Roles:<role>:Limits` overrides field by field. Unset means no cap. A zero or negative value is refused. |
| `Run:Filter:Items:<n>`, `Run:Filter:Types:<n>`, `Run:Filter:PriorityAtMost` | Which ready items the run may start (CLI: `--item`, `--type`, `--priority-at-most`). Combined with AND; unset admits all. Applies to `--dry-run` too. |
| `Run:MaxLaunches` | Exact cap on agents started in this run, retries included (CLI: `--max-launches`). At least 1. The summary names the cap when it withheld a start. |
| `Run:MaxTotalTokens` | Soft run-wide token cap (CLI: `--max-tokens`): no new agent starts once finished agents used this many tokens. Running agents are not stopped, so the total can overshoot; use `Run:Limits:MaxTokens` per agent. Counts `cli` agents only. At least 1. |
| `Run:Retry:Max` | Total launches of one item that end without progress before it is escalated. Default 2. 0 escalates after the first no-progress exit. |
| `Run:ResumeCounters` | Default `false`: attempt counters live in memory and reset when the launcher restarts. `true`: rebuild them from the run log on start. |
| `Run:Isolation` | `same-account` (default) or `sandbox`: whether agents run under the operator's own OS account or an isolated one. `setup` warns about a signing key readable by agents unless this is `sandbox`. Any other value is refused. |
| `Run:Heartbeat:Fraction` | The lease is renewed after this fraction of its remaining time. Default 0.5, between 0 and 1 exclusive. |
| `Run:Escalation:Trigger` | Workflow move that files the human question. Default `ask`. |
| `Run:Stop:File` | Creating this file ends the run: no new start, running agents stopped. Ctrl+C does the same. |
| `Run:Log:Path` | JSONL run log. Default `.agentworkflow/run/runs.jsonl`. Transcripts go in `transcripts/` beside it. |
| `Run:Env:Allow:<n>` | Extra variable names an agent inherits. Names that carry signing material or identity (`Session__Private*`, `Identity__*`) are refused. |
| `Run:Server:Command`, `Run:Server:Args:<n>` | How the agent's own server starts ([below](#run-server)). |

`Run:Filter:PriorityAtMost` admits priority numbers up to and including the value (a lower number is sooner). A child uses its top-level parent's priority. An item with no priority is not admitted.

### Prompt

| Key | Meaning |
|---|---|
| `Run:Prompt:Template` | Prompt template for every role. Unset uses the built-in one. |
| `Run:Prompt:TemplateFile` | Path to a file holding the template (relative to the working directory), read once at start. Missing, unreadable or empty is refused. Setting it together with `Template` at the same level is refused. |
| `Run:Prompt:Variables:<name>` | Your own value for `{<name>}` in the template. It overlays the built-ins, so on a name clash your value wins. Names match case-insensitively. Env form `Run__Prompt__Variables__<name>`. CLI `--prompt-var-<name> <value>` sets the same key and beats config. |
| `Run:Roles:<role>:Prompt:Template` | Prompt template for one role; overrides `Run:Prompt:Template` for that role only and takes the same placeholders. A prompt uses the role template, else `Run:Prompt:Template`, else the built-in one; a blank value counts as unset. The role key must also have `Run:Roles:<role>:Agent`, or startup is refused. |
| `Run:Roles:<role>:Prompt:TemplateFile` | Same as `Run:Prompt:TemplateFile`, for one role. |

Placeholders:

| Placeholder | Value |
|---|---|
| `{item}`, `{type}`, `{role}`, `{stage}`, `{context}`, `{feedback}` | The item's own values. |
| `{part:<name>}` | A prefetched context part, by part name. `(part '<name>' not available)` when absent. |
| `{field:<name>}` | A stored item field. Empty when absent. |
| `{<variable>}` | A variable from `Run:Prompt:Variables`. |

Any other `{x}` stays as written. Substituted text is never scanned again.

`setup` does not ship `.agents/<role>.md`. A project writes its own role prompt file and maps it with `Run:Roles:<role>:Prompt:TemplateFile` together with `Run:Roles:<role>:Agent`.

### Run server

`Run:Server:Command` and `Run:Server:Args:<n>` set how the agent's own server starts. The default is `dotnet dnx AgentWorkflow.Mcp --prerelease --yes --`, the MCP server package. Override them to run a local build, a published binary or a package from a local feed.

Example for a local feed, as env-file keys:

```text
Run__Server__Command=dotnet
Run__Server__Args__0=dnx
Run__Server__Args__1=AgentWorkflow.Mcp
Run__Server__Args__2=--prerelease
Run__Server__Args__3=--add-source
Run__Server__Args__4=<feed>
Run__Server__Args__5=--yes
Run__Server__Args__6=--
```

- `aw run` and `aw setup` (for the server entries it writes into each tool's MCP config) read the same keys from the environment, `--env-file` or, for `setup`, `local.env` and its options.
- `setup` layers process environment first, then `local.env`, then options. A `Run__Server__*` value set in your shell lands in the written `.mcp.json`.
- An override that launches through `dnx` must carry its own trailing `--` as its last argument. The override replaces the whole default launch, so nothing adds the `--` that ends `dnx`'s options before the server's.

### Tokens, turns and credentials

Token caps depend on the agent kind. `cli` counts input + output + cache-creation tokens and not cache reads. `acp` reports the context in use, which is not a running total. ACP does not standardise usage, so the ACP token cap is best effort. When an agent reports no usage the run log records `unknown`, never `0`.

`MaxTurns` is enforced for `cli` only (`--max-turns` plus a count). ACP reports no turns.

The credential an agent holds expires at the wall-clock cap plus one minute (8 hours plus one minute when no cap is set). The lease is renewed while the agent runs; the credential is not.

### Run log

Each line of the run log always has `tokens` and `turns` (`unknown` when unreported). Optional fields:

| Field | Value |
|---|---|
| `stopReason` | The agent's own stop reason, verbatim. |
| `promptChars` | Length of the prompt sent, in UTF-16 characters. |
| `input`, `output`, `cacheCreation`, `cacheRead` | The token split. `cli` only; `acp` reports no split. |

**Run log fields.** The optional fields above (`stopReason`, `promptChars`, `input`, `output`, `cacheCreation`, `cacheRead`) appear only when the agent reported them: an unreported field is omitted, never written as `0` or `unknown`, but `tokens` and `turns` still record `unknown` when unreported. `cacheRead` is not part of `tokens` and never counts toward a cap.

## Telemetry

Export is opt-in. Nothing is exported, and nothing else changes, unless `OTEL_EXPORTER_OTLP_ENDPOINT` is set.

- Set it in the `--env-file` or the process environment. The env file wins, as for every setting. A blank value counts as unset.
- Metrics, traces and logs go through the same endpoint (service `agentworkflow`). The exporter reads the standard `OTEL_*` variables.
- `OTEL_RESOURCE_ATTRIBUTES` (same sources) may carry `aw.workspace=<name>`. Absent, the working-directory name is used.

### Core call telemetry

The tool layer emits it once, so the MCP server, the `aw` verbs, `aw improve` and the `aw run` agent launches report the same instruments with the same tags.

| Instrument or span | Kind | Tags |
|---|---|---|
| `aw.tool_calls` | counter | the core tags |
| `aw.tool_call.duration` | histogram, s | the core tags |
| `aw.violations` | counter, one per violation code | the core tags and `code` |
| `aw.tool_call` | span, one per call | the core tags and `trigger` |

The core tags: `workflow`, `item`, `type`, `state`, `role`, `actor`, `tool`, `outcome`, `host`.

- A tag with no value for the call reads `none` (or `unknown` or `other` for an unrecognised value). Tags are never left out.
- `item`, `type` and `state` are those of the item the call names (for a call that only returns an item, the item in the reply). `state` is the item's state when the call was made.

| `host` | Emitted by | `tool` | `outcome` |
|---|---|---|---|
| `mcp` | the MCP server | the tool name | `ok`, `refused` |
| `cli` | an `aw` verb | the tool name | `ok`, `refused` |
| `improve` | `aw improve` | `get_item`, `query_work_items`, `submit` | `ok`, `refused` |
| `run` | an `aw run` agent launch | `launch` | `completed`, `failed`, `cap-reached`, `stopped` |

### Host extras

Each host may add instruments of its own, namespaced by host. They never replace a core instrument. They carry the core tags, except `aw.cli.startup.duration`, which carries `host` only.

| Instrument | Host | Meaning |
|---|---|---|
| `aw.mcp.request_bytes`, `aw.mcp.response_bytes` | `mcp` | Size of each request and response on the wire |
| `aw.mcp.stray_identity` | `mcp` | Calls that passed a `token` argument in connection mode |
| `aw.cli.startup.duration` | `cli` | Seconds for an `aw` verb to start its in-process host |
| `aw.run.tokens`, `aw.run.turns` | `run` | Tokens and turns an agent launch reported |

- The move counter `aw.transitions` also carries `item`, `state` (the state moved to), `actor` and `outcome`, besides its existing tags.
- `item` and `actor` are unbounded tag values on the counters and histograms. Backends should apply a retention or cardinality limit if a workflow has many items or actors.

**Durations are in seconds.** Every duration histogram, `aw.tool_call.duration` and `aw.cli.startup.duration` included, records seconds (unit `s`), as do the duration span attributes below. The events JSONL `millis` field is in milliseconds.

### Inside a call

The `aw.tool_call` span is live: it opens when the call starts, and every engine step and store call inside it is a child span. Each child span and each point below carries the context tags of its call: `workflow`, `item`, `type`, `state`, `role`, `trigger`, `tool`, `host` (no `actor` or `outcome`).

- `item` and `trigger` are what the call names.
- A `claim_next` names no item. Once it picks one, its later steps (`plan`, `commit`, the lease and writes) and the `aw.tool_call` span carry the picked id, type and state. Steps before the pick (`lease-expiry`, the `find`) read `item` `none`.
- `type` and `state` read `none` until a store read inside the call returns its item. Steps after that read carry them.

| Span or instrument | Kind | Extra tags | Meaning |
|---|---|---|---|
| `aw.engine.<step>` | span | `step` | One engine step: `guards`, `lease-expiry`, `derived`, `pending-plans`, `plan`, `commit` |
| `aw.engine.step.duration` | histogram, s | `step` | Wall time of each engine step |
| `aw.store.<op>` | span | `op` | One store call: `get`, `find`, `tokens`, `apply`, `create`, `delete`, `restore`, `acquire`, `release`, `next-id`, `release-id`, and the plan log's `plan-log.begin`, `plan-log.applied`, `plan-log.applied-so-far`, `plan-log.close`, `plan-log.open`, `plan-log.read` |
| `aw.store.duration` | histogram, s | `op` | Wall time of each store call. Each retry is its own call; a read the request memo answers makes none |
| `aw.store.backend_call` | span | | One call a store makes to its backend. On the Obsidian store, one CLI eval |
| `aw.store.backend_calls` | counter | `outcome` (`ok`, `failed`) | Backend calls |
| `aw.store.backend_call.duration` | histogram, s | | Wall time of each backend call, gate wait included |
| `aw.store.backend_gate.wait` | histogram, s | | Time a backend call waited for its backend's gate. On the Obsidian store, `ObsidianCliGate`, one CLI call at a time per vault |
| `aw.tool_call.backend_calls` | histogram | | Backend calls one tool call made; recorded only when it made one |
| `aw.tool_call.backend_duration` | histogram, s | | Backend time one tool call spent, gate wait included |

- A call that made a backend call also carries the span attributes `aw.backend_calls`, `aw.backend_s` and `aw.backend_gate_wait_s` (seconds) on its `aw.tool_call` span.
- With no listener attached (no exporter and no in-process listener) none of this runs: each step costs one check and allocates nothing.

### Agent launches

- **Launch attributes.** `aw run` hands each `cli` agent `OTEL_RESOURCE_ATTRIBUTES` carrying `aw.role`, `aw.item`, `aw.type`, `aw.state` and `aw.actor` (plus any `aw.workspace` already set). The agent's own telemetry then joins the workflow's series by the same item, role and state.
- **Telemetry for `cli` agents.** An agent inherits only the allowlisted environment. To have Claude Code export its own telemetry, add `CLAUDE_CODE_ENABLE_TELEMETRY` and each `OTEL_*` variable you need to `Run:Env:Allow:<n>`; a variable not listed there is not passed to the agent.

## Improve (`aw improve`)

Settings for the `aw improve` command ([user guide](user-guide.md#find-recurring-friction-aw-improve)). The server never reads them.

- Same sources and `__` env form as above (`Improve__Intake__FlagType=flag`). List keys take an index (`Improve__Detect__Types__0=story`).
- The command reads and writes through the same engine as the server, so it needs the `Workflows:` and `Store:` settings and no token. It acts as `Improve:Role`; that role's moves and guards apply to it.
- Every state, trigger, type, role and part name below is yours to set. The command names none.
- An unknown `Improve:` key (a misspelling) is refused with exit 2, and the key is named.
- `samples/improve.env.example` holds a full set for the sample workflows. There `Anchor:ChildrenProperty` is `items`, `Parts:Title` is `title` and `BaselineMetric` is `flag-recurrence`.

| Key | Used by | Meaning |
|---|---|---|
| `Improve:Role`, `Improve:Actor` | all | Identity the command runs as: a role of the workflow, and an actor name for the history. Both required. |
| `Improve:Detect:Types:<n>` | detect | Item types to measure. At least one. |
| `Improve:Detect:EscalationStates:<n>` | detect | Entering any of these states counts as an escalation. |
| `Improve:Detect:SkipReconcileCodes:<n>` | detect | Items with a blocking reconcile finding of one of these codes are listed as skipped, not measured. |
| `Improve:Detect:WindowDays` | detect | Days of history measured. Default 14. |
| `Improve:Intake:FlagType`, `Improve:Intake:FlagOpenState` | intake, verify | Type of the flag items and the state in which one is open. |
| `Improve:Intake:SignaturePart` | intake, verify | Part of a flag that holds its signature (a flag carries it in the `signature` property of `report-issue`). Also the part an improvement stores its signature in. |
| `Improve:Intake:SignaturePattern` | intake, verify | Regular expression a normalised signature must match. Default: exactly three fields separated by a pipe character, none empty or containing one. Other flags are listed as unsigned and ignored. |
| `Improve:Intake:ResolveTrigger` | intake | Move that closes an evidence flag. Must be permitted to `Improve:Role` on the flag. |
| `Improve:Intake:Anchor:Item`, `Improve:Intake:Anchor:Trigger` | intake | Improvements are filed as children of this item by firing this trigger on it. The trigger must file items of `ImprovementType`. |
| `Improve:Intake:Anchor:ChildrenProperty` | intake | Property of the anchor trigger's output that lists the items to file. Required. |
| `Improve:Intake:ImprovementType` | intake | Type of the item filed. |
| `Improve:Intake:BaselineMetric` | intake, verify | Metric name written into, and expected in, the baseline JSON. Required. |
| `Improve:Intake:Parts:Title` | intake | Part that receives the improvement title. Required. |
| `Improve:Intake:AbsorbStates:<n>` | intake | An existing improvement in one of these states still takes new flags: they are resolved and nothing is filed. |
| `Improve:Intake:Parts:Baseline`, `Improve:Intake:Parts:Evidence` | intake, verify | Parts the improvement stores its baseline (JSON) and its evidence flag ids in. |
| `Improve:Intake:TitlePrefix` | intake | Prepended to the signature to make the improvement title. |
| `Improve:Verify:AppliedState` | verify | An improvement counts as applied from its latest entry into this state. |
| `Improve:Verify:Window:Days`, `Improve:Verify:Window:CompletedItems` | verify | The observation window: days since applied, and/or items finished since. Set at least one. With both, both must hold. |
| `Improve:Verify:CompletedTypes:<n>`, `Improve:Verify:CompletedStates:<n>` | verify | Items of these types that entered one of these states after the improvement was applied count toward `CompletedItems`. Required with it. |
| `Improve:Thresholds:SendBacksPerItem`, `StateEntriesPerItem`, `EscalationsPerItem` | detect | `detect` exits 1 when an item reaches any of them. Default 3 each. |
| `Improve:Thresholds:FlagsPerSignature` | intake | Open flags with one signature before an improvement is filed. Default 3. |
| `Improve:Thresholds:Recurrence` | verify | Open flags with the improvement's signature that count as a regression. Default 2. |

- Writes that lose a race with another writer retry under `Engine:Retry:*`.
- A query that the `Reporting:MaxItems` cap cuts short fails the command and does not report a partial list. Raise the cap.

## Work-item ID prefix

Ids of root items come from the workflow file. This type gives `PROJ-001`:

```yaml
root:
  id-prefix: PROJ-
  id-width: 3
```

`setup [--id-prefix <P>]` reports the prefix in use, or asks for one when a root has none ([user guide](user-guide.md#setup)). It edits only the workflow file the server is configured with, only flow-style `root: {...}` lines without a prefix, and writes `<P>-` (a trailing `-` is added when missing).

## Work-item store

Pick one with `Store:Kind` (`Store__Kind`): `file` (default) or `obsidian`. `setup` defaults to `file`.

### file

Nothing to install. Each item is one JSON file, `<Root>/<NotesFolder>/<id>.json`, holding the state and the item's fields.

- `Store:File:Root`: absolute, must exist. `setup` uses `<project>/.agentworkflow/items` and gitignores `.agentworkflow/`.
- `Store:File:NotesFolder` (default none, relative to Root) and `Store:File:TempFolder` (default `.agentworkflow`, relative to Root; holds the plan log under `plans/`).
- Leases are sidecar files under `.leases/`, and id counters sit under `.counters/`, in the items folder. Do not edit them.
- Concurrency token: a hash of the file bytes. A write after any other edit is refused with `stale-token` and never merged.

Where to put it:

- Place the root on a local disk. Do not share it between Windows and WSL (for example `/mnt/c/...`) or over a network share. The processes then do not see each other's file locks, and updates can be lost or torn.
- On Linux, do not set `DOTNET_SYSTEM_IO_DISABLEFILELOCKING`. It turns off .NET's file locks and with them the store's cross-process safety.

Caveat: agents with file access can edit item files directly, so the isolation is weaker than Obsidian's. Deny agents write access to the store folder where your tool allows it (for example Claude Code `settings.json` deny rules), and keep the root outside agents' scope.

### obsidian

One note per item, `<Folder>/<id>.md`, driven through the Obsidian command line (`obsidian eval`). Obsidian must be running with its command line enabled. The server still starts while Obsidian is closed; tool calls report the outage until it is reachable.

#### Obsidian settings

- `Store:Obsidian:Folder`: default `work-items`, vault-relative.
- `Store:Obsidian:Command`: default `obsidian`. It must resolve on `PATH` to the Obsidian console CLI.
  - On Windows that is `Obsidian.com`, registered through Settings > General > Command line interface (Obsidian 1.12.4+).
  - A bare name is resolved through `PATH` and `PATHEXT` (`.COM` before `.EXE`). `Obsidian.exe`, the GUI binary, prints nothing, so listings come back blank.
  - A value with a directory part is used as given.
- `Store:Obsidian:Vault`: default unset, meaning the CLI's active vault.
- `Store:Obsidian:ListBatchSize` (default 100), `Store:Obsidian:TimeoutSeconds` (default 30).
- `Store:Obsidian:TraceEvalDir`: default unset. Debug aid: each script is also written to a file in this folder. Scripts hold item text, so keep the folder private.

**Long scripts.** Obsidian 1.14.4's CLI mishandles a `code=` argument over about 4100 characters: the app shows a JavaScript error dialog and the call prints nothing.

- A script over 2000 characters is written to a file in `Store:Obsidian:ScriptDir`, and the argument is a short loader that reads it.
- The file is deleted after every call (also on failure, timeout or cancel). The first long script of a process also deletes `aw-eval-*.js` files in that folder older than 1 hour that a killed process left.
- The folder must be readable by the Obsidian app, so Obsidian must run as the same user on the same machine.
- Replies from the app are pure ASCII (non-ASCII is `\uXXXX`-escaped), so the console code page cannot corrupt a note.

**Listing.** Queries, new ids and reports read the folder in batches of `Store:Obsidian:ListBatchSize` notes, one CLI call each. `obsidian eval` prints nothing when a script runs past about a second, so one call cannot read hundreds of notes.

| Listing | Cost |
|---|---|
| Filtered by state or by a string field | Checks Obsidian's metadata cache first and reads only the notes that may match: one call per batch of matches (one call when fewer than a batch match). |
| Unfiltered | One call per batch of the whole folder. |

- A failed batch is retried under `Engine:Retry:*`. If it still fails the whole call fails (`internal-error` naming the store's code), never an empty result.
- `obsidian-no-output` while listing: lower `Store:Obsidian:ListBatchSize`.

**Note layout.** The note is YAML properties (`state` plus the item's fields) and a body. Each part goes where its schema shape says:

| Part | Stored as |
|---|---|
| A markdown string (or `aw-render: {as: section}`) | A `## <heading>` section |
| A keyed list such as criteria | A `## <heading>` section of `- AC1: text` bullets |
| Anything else | A property |

- The heading is `aw-render.heading`, else the part's `title`, else its name.
- Body sections no part names are kept as written. Human edits to the properties are read back whatever their order or quoting.
- A part that is neither a scalar, a list of scalars, a section nor a list (such as an object) and has no `aw-render` hint is stored as YAML in the properties, which Obsidian shows poorly. Startup logs and `validate-workflow --Store:Kind obsidian` print warning `part-unhinted`.
- Two body parts with one heading fail the load (`part-unplaceable`).

#### Obsidian concurrency and size

- Concurrency token: the vault's hash of the note text.
- A note over 256 KiB (262,144 UTF-8 bytes of the stored text, frontmatter plus body) is refused with `obsidian-note-too-large` before any write. A rollback restore is never refused.
- Older configs that still set a script-length key open unchanged; the value is ignored.
- The Obsidian store keeps no plan log of its own: set `Engine:PlanLogPath`.

## Worktree and commands

There is no `open_worktree` tool. A catalog command that a workflow runs opens the worktree, typically:

```yaml
before:
  - command: open-worktree
    with:
      base: main
  - prune-worktrees
  - attach-worktree
after:
  - remove-worktree
```

`before` goes on a claim and `after` on the submit that finishes the work. `samples/features/18-commands.workflow.yaml` opens the worktree on the dev's task claim, runs lint and tests there, and removes it when the review approves. `samples/commands.yaml` defines `open-worktree` and `remove-worktree`.

| Variable | From |
|---|---|
| `{branch}` | `Worktree:BranchPattern` |
| `{repo}` | `Worktree:RepoRoot` |
| `{worktree}` | `Worktree:RepoRoot` + `Worktree:PathPattern` |
| `{item.parent.branch}`, `{item.parent.worktree}` | The same for the item's parent. A child task works in its parent's tree. |
| `{links.<kind>.branch}` | The branches of the item's stored relation targets of that kind (`{links.depends-on.branch}`), comma-joined in stored order, as one argument. Empty when the item has none. Any kind name works. |

- The variables work in command args and `with` values.
- `samples/commands.yaml` uses `{links.depends-on.branch}` in `task-changed-files`, which the sample task submits run to judge only a task's own changes: what differs from the code it inherited from `main` and the story branch or, while there is no story branch, its `main...HEAD` files minus those of its `depends-on` sibling branches (a missing sibling branch is skipped, so its files count as the task's own). The scope check (`changed-files` and `task-changed-files`) guards against agent mistakes, not deliberate bypass: an agent with git access can move a local ref (a sibling branch or `main`) to hide its edits, and code review still sees the full diff. Hardening is tracked in AGENTWF-US-477. See [Scope at submit](workflow-reference.md#scope-at-submit).
- Without `Worktree:RepoRoot`, they have no value and a command using them fails when it runs.
- `validate-workflow` takes `--commands` and `--repo-root` (or `Worktree__RepoRoot`).
