# Dev setup

Build, test and run AgentWorkflow from source. Code layout: [architecture.md](architecture.md). Contributor workflow: [CONTRIBUTING.md](../CONTRIBUTING.md). CI and releases: [releasing.md](releasing.md).

## Publishing

- Push to `staging`, never `main`. CI builds and tests the commit, then fast-forwards `main` to it and releases. `main` is protected: see [releasing.md](releasing.md#main-protection).

## Development setup

Needs the .NET 10 SDK (`global.json` pins 10.0.100 with `rollForward: latestFeature`). Cloud sessions: `apt-get install dotnet-sdk-10.0`.

```sh
dotnet build
dotnet test
dotnet build src/AgentWorkflow.Mcp -c Release
dotnet build src/AgentWorkflow.Cli -c Release
```

### Run from source

For local iteration. The release path is in the [README](../README.md).

```sh
export Workflows__default__Path=$PWD/samples/default.workflow.yaml
export Store__Kind=file Store__File__Root=$PWD/.agentworkflow/items
export Session__PublicKeyPath=$HOME/.agentworkflow/keys/<project>.public.pem  # from setup
dotnet src/AgentWorkflow.Mcp/bin/Release/net10.0/AgentWorkflow.Mcp.dll
```

- Instead of env vars, put the settings in a `KEY=VALUE` file and pass `--env-file <path>`. `setup` writes `.agentworkflow/local.env` for this.
- Precedence, highest first: command-line options, `--env-file` (a later file wins), real env vars, `appsettings`. A key in the env file overrides the real env var of the same name. Without `--env-file`, env vars apply.

### Mint a token

One server process serves every agent. The token carries role and actor.

```sh
dotnet src/AgentWorkflow.Cli/bin/Release/net10.0/AgentWorkflow.Cli.dll mint-token --workflow default --role dev --actor dev-1 --env-file .agentworkflow/local.env
```

- Key lookup: the private key next to the public key (`Session__PublicKeyPath`) that `--env-file .agentworkflow/local.env` sets, so run it from the project root. Only with no public key set does it fall back to `<keys-dir>/<workflow>.private.pem` (`default.private.pem` here), which `setup` does not write. Override with `--private-key <file>` or `--keys-dir <dir>`.
- The key is passphrase-encrypted: the command asks on the console (headless: [configuration](configuration.md)).
- Connection identity: pass the output to the server as `Identity__Credential`. The tools then list no `token`.
- To test the packaged tool instead, use [Local pack](#local-pack). It builds into a local feed, so a running server never locks the build.

## Testing

`dotnet build`, `dotnet test`. xUnit v3 on Microsoft.Testing.Platform. Libraries: Shouldly, NSubstitute, AutoFixture (+ `AutoFixture.Xunit3`), `FakeTimeProvider`.

| Test | Covers |
|---|---|
| `AgentWorkflow.Core.Tests` | Engine, loader, commands, in-memory stores. `StoreContract`, `IndexContract`, `ItemLeaserContract`, `IdCounterContract`, `StoreCapabilityContract` are abstract suites the in-memory store and each real store derive from |
| `AgentWorkflow.Stores.Tests` | File and Obsidian stores. Obsidian tests run over a stub of the `obsidian` command; the live test runs only with `OBSIDIAN_CLI_LIVE_FOLDER` set and Obsidian running |
| `AgentWorkflow.Tests` | Application use cases, Composition wiring, Mcp host, tools, architecture rules, docs |
| `Integration/RealServer.cs`, `Mcp/Reading/StdioSmokeTests` | Production composition behind a real MCP client; a real process over stdio |
| `RunEndToEndTests` | `aw run` end to end |
| `Samples/`, `DogfoodWorkflowTests` | Sample workflows load and their docs stay consistent; `samples/agentworkflow.dogfood.workflow.yaml` is pinned |

Skipped on purpose: the path-casing test on a case-sensitive file system; the named-lock `SharedAppend` tests on Windows.

### No background processes

- `Directory.Build.props` turns off the shared compiler server. `Directory.Build.rsp` turns off MSBuild node reuse.
- The sample command catalog sets `MSBUILDDISABLENODEREUSE`, `DOTNET_CLI_USE_MSBUILD_SERVER` and `UseSharedCompilation` in the `env` of its `dotnet` commands. Copy those three into the `env` of your own `dotnet` commands.
- Cost: a few seconds per build.

### Scratch writes

The repo's `.claude/settings.json` hook runs `scripts/hooks/Block-TmpWrites.ps1` through `pwsh` (on PATH) from `$env:CLAUDE_PROJECT_DIR`.

- It refuses agent writes to system temp. Scratch goes in `<worktree>/.scratch/`.
- With `CLAUDE_PROJECT_DIR` unset the script is not found and the hook does not block.

### Checkout stays untouched

Test runs must not change the checkout's branches or worktree registrations. CI records them before `dotnet test` and compares after (`scripts/check-checkout-untouched.ps1`). The script also keeps a deliberately stale worktree entry, which a prune would show as a change.

Locally, from the repo root in pwsh:

```powershell
./scripts/check-checkout-untouched.ps1 -Repo . -State .scratch/checkout.state -Mode Record
dotnet test
./scripts/check-checkout-untouched.ps1 -Repo . -State .scratch/checkout.state -Mode Compare
```

`Compare` exits 1 and prints the diff when something changed.

### Dogfood workflow sample

`samples/agentworkflow.dogfood.workflow.yaml` is the copy of `agentworkflow.workflow.yaml` this repo serves for its own items (prefixes `AGENTWF-US-`, `AGENTWF-SPIKE-`, `AGENTWF-IMPR-`). After editing the sample, run `scripts/new-dogfood-workflow.ps1`.

### Test under load

A busy CI runner can break a check that passes on an idle machine. `scripts/test-under-load.ps1` repeats the session-cleanup checks (`The_session_files_are_deleted_once_the_server_has_initialised_not_only_at_the_end` and `An_acp_agent_that_holds_the_config_briefly_still_ends_with_no_session_files`) under load and reports how many runs pass.

```powershell
./scripts/test-under-load.ps1            # 50 runs, one CPU burner per logical core, one disk writer
./scripts/test-under-load.ps1 -Runs 10   # fewer runs
./scripts/test-under-load.ps1 -Target tests/AgentWorkflow.Core.Tests/AgentWorkflow.Core.Tests.csproj -All -Runs 10   # every test of one project
./scripts/test-under-load.ps1 -Target AgentWorkflow.slnx -All -Runs 10             # every test of the solution
```

- It builds the target once, starts the load, then runs the selected tests `-Runs` times (default 50; below 1 is refused and starts no load). By default these are the two session tests (`-Methods`).
- `-Target` is a `.csproj` or `.slnx` path relative to the repo root (default: the `AgentWorkflow.Tests` project). A path that is absolute, outside the repo, missing or of another type is refused with exit code 2 and starts no load.
- `-All` runs every test of `-Target` instead of the two session tests; `-Methods` is ignored. A solution `-Target` needs `-All`. A run passes when the exit code is 0 and every project ran at least one test. With `-Methods`, each method first runs alone before any load starts; a name that matches no passing test is refused with exit code 2. A loaded run then passes when its total equals the sum of those counts (a theory counts once per case).
- `-Burners` sets the burner count (default: logical cores); `-Configuration` the build configuration (default `Release`).
- Only the processes it starts are stopped, by id, in `finally`: on a normal end, a failure and Ctrl+C.
- Log: `.scratch/test-under-load.log` (the process ids, one line per run, the output of each failing run). The last line reads `result: 50/50 passed`.
- Exit code 0 when every run passed, 1 otherwise.

## Local pack

`scripts/pack-local.ps1` packs both tools (`AgentWorkflow.Cli` and `AgentWorkflow.Mcp`) into a local folder feed.

| Setting | Value |
|---|---|
| Feed | `$env:AW_LOCAL_FEED`, else `~/.nuget-local` |
| Version | `<next>-local.<timestamp>`. `<next>` comes from GitVersion, so it sorts above released versions |
| Build location | A temp artifacts path, so a running server never blocks it |
| Pruning | Each pack deletes all but the newest two local versions (`-Keep`) from the feed and the global package cache |

A plain `dotnet pack AgentWorkflow/src/AgentWorkflow.Cli -c Release -o <feed>` needs no version flags. Each build instance writes its own GitVersion file, `obj/gitversion.<id>.json` (`Directory.Build.props`), so parallel RID packs of one project never read a file another instance is writing. The files are gitignored and accumulate in `obj/` until `dotnet clean`, which removes them. Under an artifacts path (`-p:ArtifactsPath`) GitVersion keeps its default file.

### Use the packed server

Point a project `.mcp.json` at:

```text
dotnet dnx AgentWorkflow.Mcp --prerelease --add-source <feed> --yes
```

Reconnect after each pack.

`aw run` and the agent launches from `aw setup` start the server through `dnx` too. The tool verbs run in process and need no server launch. `dnx` finds a local feed only if a `NuGet.config` lists it. Otherwise set `Run:Server:Command` and `Run:Server:Args` ([configuration](configuration.md#run-aw-run)), or pass `--source <feed>` to `aw setup` for the default launch.

### Install `aw` from the feed

```sh
dotnet tool install --global AgentWorkflow.Cli --prerelease --add-source <feed>
dotnet tool update  --global AgentWorkflow.Cli --prerelease --add-source <feed>   # after a newer pack
aw <command>
```

A private NuGet feed works the same way: upload the `.nupkg` there and swap `--add-source` for that feed.

## README walkthrough GIF

`scripts/record-readme-gif.ps1` records the animated GIF at the top of the README: the readme workflow in the [workflow viewer](workflow-viewer.md), one rest picture per state in the order of the built export, and the in-between pictures of every step change (the viewer's state-change motion), ending with a step back to the first state so the loop has no hard cut.

```sh
pwsh scripts/record-readme-gif.ps1
pwsh scripts/record-readme-gif.ps1 -Browser 'C:/Program Files/Google/Chrome/Application/chrome.exe'
```

| Tool | Use |
|---|---|
| Edge or Chrome | One headless session driven over the DevTools protocol on `127.0.0.1` (a throwaway profile under `artifacts/readme-gif/profile`; the browser is stopped by process id when the script ends). Found in the usual Windows install folders, then on `PATH`; `-Browser` names an executable |
| ffmpeg | Encodes the pictures, with their own delays, into one looping GIF |
| Python | Serves the locally built site on `127.0.0.1` (the viewer needs http, not `file://`) |

- The script builds the site into `artifacts/readme-gif/` with `scripts/build-workflow-pages.ps1`, so the committed `docs/workflows` stays untouched and no deployed site is needed.
- It clicks each state node in turn and keeps the screencast pictures (fallback: `Page.captureScreenshot` polling). Rests last 2.5 s; in-between pictures keep their real delay (40 to 400 ms).
- Checks, each failing the run with a message naming the step: every step change has at least 2 consecutive in-between pictures that differ from each other and from both rests (`no in-between picture for <from> -> <to>`); each rest shows the diagram with that state selected, its detail panel and the highlighted configuration lines; the viewer's computed durations are real (detail panel, selection, highlight, dimming fade, action unfold: more than 0 and under 0.5 s); with reduced motion on, a state click and an action click show no in-between picture and every duration is 0.
- Output: `docs/images/readme-walkthrough.gif`, written under a temp name and moved only after every check passes and the size is under 5000000 bytes. A failed run keeps the committed GIF as it was.
- `-Aw <command>` passes the command that runs `aw` (for example `dotnet,<path>/AgentWorkflow.Cli.dll`) to `scripts/build-workflow-pages.ps1`; without it that script builds the Release CLI once.
- Rerun after a change to the viewer UI, its motion or to `samples/readme.workflow.yaml`, then commit the GIF. CI does not run it (no browser there); `ReadmeViewerLinkTests` checks the committed GIF's frame delays and size.
- A missing tool stops the run with `record-readme-gif: <tool> not found`.

## Role agents and models

- `.claude/agents/<role>.md`: one Claude Code subagent per role of `samples/agentworkflow.workflow.yaml` (architect, spec-reviewer, business-analyst, qa, dev, code-reviewer, security-reviewer). Each points at `.agents/<role>.md` and the `docs/agents/` guides. Only `dev` has Edit and Write.
- Models: Opus for architect, spec-reviewer, business-analyst, qa, code-reviewer and security-reviewer, because their decisions (designs, definitions, test plans, reviews) compound downstream. Sonnet for dev: mechanical work against fine-grained tasks.
- `aw run`: `samples/run/default.env.example` maps the same roles to `.agents/<role>.md` prompts and to `opus`/`sonnet` agents. Append it to `.agentworkflow/local.env`. The model names appear only in each agent's `Args`.
