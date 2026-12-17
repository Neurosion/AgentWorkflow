# Releasing AgentWorkflow

What CI builds, and what a release ships.

## CI

`.github/workflows/ci.yml`.

- Every push or pull request to `main` builds and runs the tests.
- Every push to `main` that passes the build and tests also releases. A manual run on `main` does too.

## Versions

GitVersion (`gitversion.yml`).

| Commit | Version |
|---|---|
| Push to `main`, no marker | Last release tag + 1 patch (0.1.0 with no tag) |
| Message has `+semver: minor` or `+semver: major` | Bigger bump |

The release is tagged `v<version>`.

## What a release ships

- Both NuGet packages: `AgentWorkflow.Cli` (a global tool with command `aw`) and `AgentWorkflow.Mcp` (the server).
- Single-file binaries of both for each platform, on a GitHub Release. One asset per executable per RID in that project's `RuntimeIdentifiers`:
  - Names: `agentworkflow-cli-v<version>-<rid>` and `agentworkflow-mcp-v<version>-<rid>`.
  - Archive: `.zip` for `win-*`, `.tar.gz` otherwise.
  - The Cli binary is named `AgentWorkflow.Cli`. Users save or rename it `aw` on their PATH.
  - List the names without publishing: `bash scripts/release-assets.sh`.
- Optionally, the packages pushed to a NuGet feed.

### NuGet push

| Setting | Where |
|---|---|
| `NUGET_SOURCE` (feed URL) | Repository variable |
| `NUGET_API_KEY` | Secret. Needed only when `NUGET_SOURCE` is set |

- `NUGET_SOURCE` unset: the job builds the packages, shows a notice, keeps them as the `nupkgs` workflow artifact and pushes nothing.
- Pushes use `--skip-duplicate`.
- Registry manifest: `src/AgentWorkflow.Mcp/.mcp/server.json`. Publishing it to the MCP registry is a separate manual step and needs the package on its feed first.

### Runs queue

Runs on `main` queue one at a time ([`ci.yml`](../.github/workflows/ci.yml)). A push cancelled while queued ships in the next push's release, so version numbers have no gap.

### Re-runs

- Re-run a failed release from its workflow run (**Re-run failed jobs**). It computes the same version, keeps an existing release and replaces its assets.
- A re-run uses the workflow file of its own commit. Never re-run a run for a commit whose `ci.yml` has no `Refuse a re-run overtaken by a later release` step.
- Re-running an untagged run after a later commit is released fails before it builds or uploads anything. Check, after `git fetch --tags`:

  ```sh
  git tag --list 'v*' --contains <sha>
  git tag --list 'v*' --points-at <sha>
  ```

  A tag from the first and none from the second means a later release holds the commit.

## Releasing the plugin

Sample launch commands are unpinned (`dnx AgentWorkflow.Mcp --prerelease` takes the newest), so a release needs no sample edits.

- `dotnet build` and `dotnet pack` both run the `CopyDocsToPlugin` target in `src/AgentWorkflow.Cli/AgentWorkflow.Cli.csproj`. It copies the shipped docs, `docs/agents/*.md`, the workflow metaschema and the config templates into `samples/claude-code/plugin/`.
- Commit the copies. Never edit them by hand.
- No plugin version to bump. `samples/claude-code/plugin/.claude-plugin/plugin.json` has no `version`, so each commit is a new plugin version. `.claude-plugin/marketplace.json` serves the plugin from that folder.
