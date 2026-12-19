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

## Publishing to the public repo

The public repo's `main` tracks the local branch public-release, a history-free root. Local `main` carries private history, so never merge it there. `scripts/sync-public.ps1` publishes `main`'s tree as one new commit on public-release.

```sh
pwsh scripts/sync-public.ps1 -Since <main sha>   # first run only
pwsh scripts/sync-public.ps1                       # later runs read the Synced-From trailer
git push origin public-release:main                # the script prints this; a human runs it
```

- Parameters: `-Source` (default `main`), `-Target` (default public-release), `-Since`, `-Repo`.
- The new commit has public-release's tip as its only parent and `main`'s tree. Subject `sync: publish <short sha>`; body lists the subjects of non-merge `main` commits since the last sync, oldest first; trailer `Synced-From: <full main sha>`.
- First run: the tip has no `Synced-From` trailer, so pass `-Since`. `-Since` is the `main` commit whose tree equals the public-release tip; it must be an ancestor of `main`. A public-release commit sha is refused. Find it by matching the tip's tree against `main`'s log:

  ```sh
  git rev-parse public-release^{tree}       # e.g. 4b825dc...
  git log main --format='%H %T'             # the line with that tree: its first column is the -Since value
  ```
- Equal trees: no commit, exit 0.
- Refuses, writing nothing, when public-release is checked out in any worktree, when the sync point is missing or not an ancestor, or when a tracked path in `main`'s full tree matches the denylist (case-insensitive, any depth):
  - `.env`, `.env.*` or `*.env`, except under `samples/`
  - `*.pfx`, `*.key`, `*.pem`, `*.p12`, `*.pkcs12`, `*.jks`, `*.kdbx`, `*.tfvars`, `*.keystore`, `id_rsa`, `id_ed25519`, `id_ecdsa`, `id_dsa`
  - `.npmrc`, `.netrc`, `.pgpass`, `credentials.json`, `secrets.json`, `appsettings.*.json` (plain `appsettings.json` is allowed)
  - any `.agentworkflow` folder
  - `.claude/settings.local.json` at any depth
  - any path segment starting `.scratch`
- `-Source`, `-Target`, `-Since` and `-Repo` values starting with `-` are refused.
- The script never pushes and never touches a working tree.

```text
before: public-release  d9073f96 - 43a31947 - 357da708
after:  public-release  d9073f96 - 43a31947 - 357da708 - X
        X = sync: publish 1e26b6dc

            fix(AGENTWF-US-438): ...
            feat(AGENTWF-US-443): ...

            Synced-From: 1e26b6dc...
        tree(X) == tree(main); parents(X) == [357da708]
```
