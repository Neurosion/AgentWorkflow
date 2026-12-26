# Releasing AgentWorkflow

What CI builds, and what a release ships.

## CI

`.github/workflows/ci.yml`.

- Every push to `staging` and every pull request to `main` builds and runs the tests on all three operating systems.
- When all three build-and-test legs pass on a `staging` push, the `promote` job fast-forwards `main` to that commit with `scripts/promote-main.ps1`. `release` and `pages` then run in the same run. Nothing else moves `main`; `main` is [protected](#main-protection).
- A red leg leaves `main` where it was and skips promote, release and Pages.
- A manual run on `main` builds and tests only.
- The push to `main` uses the `PROMOTE_TOKEN` secret ([Promote token](#promote-token)): GitHub refuses a push with the built-in `GITHUB_TOKEN` when the commits change `.github/workflows/`.

## Versions

GitVersion (`gitversion.yml`).

| Commit | Version |
|---|---|
| Push to `staging`, no marker | Last release tag + 1 patch (0.1.0 with no tag) |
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

### Version stamping

- The job computes the version once (`Compute version`) and passes it to every `dotnet pack` and `dotnet publish` as `-p:Version=<semver>` with `-p:DisableGitVersionTask=true` (`RELEASE_PROPS`).
- GitVersion.MsBuild stays off in the release job, so every package carries the one computed version and no build reads or writes a GitVersion file. Local builds leave it on; each build instance writes its own `obj/gitversion.<id>.json` ([dev-setup](dev-setup.md#local-pack)).
- An empty version fails `Compute version` before anything is built.

### Runs queue

Runs on `staging` queue one at a time ([`ci.yml`](../.github/workflows/ci.yml)). A push cancelled while queued ships in the next push's release, so version numbers have no gap. A re-run of an older push after a newer one promoted fails as a stale run (`main` already contains it) and changes nothing.

### Re-runs

- Re-run a failed release from its workflow run. It computes the same version, keeps an existing release and replaces its assets.
- Which button depends on where the run failed. `promote` outputs `publish=true` when it moved `main`, or when `main` is already at the commit and no `v*` tag points at it.
  - Release failed before the tag exists: **Re-run all jobs** works. `main` is already at the commit with no tag, so `publish=true` and release and Pages run again.
  - Failure after the tag (asset upload, NuGet push), or Pages failed after a good release: use **Re-run failed jobs**. It keeps the `promote` outputs. **Re-run all jobs** gives `publish=false` (the tag exists) and skips release and Pages.
- A pack that fails with `MSB4181` or `JsonException ... gitversion.json` means a pack ran without `$RELEASE_PROPS` (see Version stamping), so GitVersion ran in the release job. Fix `ci.yml`; re-running does not help.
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

## Workflow pages

`scripts/build-workflow-pages.ps1` turns every shipped workflow (`samples/*.workflow.yaml` and `samples/features/*.workflow.yaml`) into a repository page and a site entry. Rerun it after any change to a sample workflow or to the viewer.

```sh
pwsh scripts/build-workflow-pages.ps1
pwsh scripts/build-workflow-pages.ps1 -Aw dotnet,src/AgentWorkflow.Cli/bin/Release/net10.0/AgentWorkflow.Cli.dll
```

- Per workflow it runs `aw export-workflow` and `aw diagram --layout split`.
- Without `-Aw` it uses `$env:AW`, and without that it builds the Release CLI once.
- Repository pages: `docs/workflows/<sample path minus .yaml>.md` (`kanban.workflow.md`, `features/01-minimal.workflow.md`). The site JSON uses the path minus `.workflow.yaml` (`workflows/kanban.json`). `docs/workflows/README.md` indexes them. GitHub renders their Mermaid. Commit them; never edit them by hand.
- Site: `artifacts/site` holds `workflows/index.html` (one entry per workflow), the export JSON files, a byte copy of the viewer and a root page that redirects to `workflows/`.
- Parameters: `-SiteUrl` (default `https://neurosion.github.io/AgentWorkflow/`) is the address in each page's viewer link; `-Viewer` (default `viewer/`) is the viewer folder copied into the site; `-Samples`, `-Commands`, `-PagesOut` and `-SiteOut` move the inputs and outputs.
- Output is deterministic: two runs give identical bytes.

### All or nothing

- The script builds everything in `artifacts/workflow-pages.staging`, then swaps it into `docs/workflows` and `artifacts/site`. The folder is shared, so never run the script while `dotnet test` runs in the same worktree.
- A workflow that fails to export or diagram stops the run with exit code 1. The message `build-workflow-pages: <sample path>: <aw output>` names the file, and no output changes.
- A successful run deletes pages and site files of samples that no longer exist.

### Drift test

`WorkflowPagesDriftTests` reruns the script on the real samples into a scratch folder and compares it with the committed `docs/workflows`. A failure means a sample or the viewer changed without a rerun: run the script and commit the changed pages. The failure lists the missing, extra and differing files. CI repeats the check with `git diff --exit-code -- docs/workflows`.

### Check locally over http

The viewer loads a workflow from an address, so a page opened from disk (`file://`) loads nothing.

```sh
pwsh scripts/build-workflow-pages.ps1
python -m http.server 8000 --directory artifacts/site
```

Open `http://localhost:8000/workflows/` and select each entry. It opens the viewer with that workflow loaded, with no file picker and no error in the browser console.

### Publishing

- The site is `https://neurosion.github.io/AgentWorkflow/`. A job in `.github/workflows/ci.yml` deploys `artifacts/site` in the run that promoted `main`, after the build and tests pass. The github-pages environment must allow `staging` ([Main protection](#main-protection)); otherwise the deploy is rejected.
- Enable Pages only after AGENTWF-US-484 (viewer hardening) lands, because a public viewer fetches any `?url=` address. A human sets Settings > Pages > Source to GitHub Actions.
- Until Pages is enabled, the viewer links in the repository pages and the site address do not work.

## Publishing to the public repo

The public repo's `staging` receives the local branch public-release, a history-free root, and CI promotes it to `main`. Local `main` carries private history, so never merge it there. `scripts/sync-public.ps1` publishes `main`'s tree as one new commit on public-release.

```sh
pwsh scripts/sync-public.ps1 -Since <main sha>   # first run only
pwsh scripts/sync-public.ps1                       # later runs read the Synced-From trailer
git push origin public-release:staging             # the script prints this; a human runs it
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

## Re-sync staging

Promotion only fast-forwards. If a commit reaches `main` any other way (a merged pull request), the next `staging` push no longer contains it and the run fails with `main moved independently: main <sha> is not an ancestor of <sha>`. `main` is unchanged.

Merge `main` into the local public-release itself, so every later sync builds on the merge. `<synced>` is the `Synced-From` sha in the trailer of the public-release tip (`git log -1 --format=%B public-release`). The merge commit needs the same trailer, or the next sync asks for `-Since <synced>`.

```sh
git fetch origin
git worktree add ../aw-resync public-release     # the script refuses a checked-out target, so remove it afterwards
git -C ../aw-resync merge --no-ff origin/main -m "merge: bring main into public-release" -m "Synced-From: <synced>"
git worktree remove ../aw-resync
git push origin public-release:staging
```

- The pushed commit descends from `main`, so promotion fast-forwards `main` to it.
- Port the pull request's change into local `main` before the next sync. The sync copies `main`'s tree, so a change that exists only on public `main` is reverted.
- A stale run (`main` already contains the pushed commit) is not this case: nothing is wrong, `main` already has the work.

## Promote token

The `promote` job pushes `main` with the fine-grained personal access token stored as the Actions secret `PROMOTE_TOKEN`. The built-in `GITHUB_TOKEN` cannot push commits that change `.github/workflows/`.

1. GitHub > Settings > Developer settings > Fine-grained tokens > Generate new token. Resource owner: the repo owner. Repository access: Only select repositories, this public repo only.
2. Repository permissions: Contents: Read and write; Workflows: Read and write. Nothing else.
3. Set an expiry and note the date.
4. Repo > Settings > Secrets and variables > Actions > New repository secret, name `PROMOTE_TOKEN`, value the token.
5. Check: the next `staging` push promotes `main`.

Renew before the expiry date: generate a new token with the same settings and update the secret. A missed renewal fails the `promote` job at checkout with `PROMOTE_TOKEN was rejected`; `main` stays where it was. An unset secret fails with `PROMOTE_TOKEN secret is not set`. A token without Workflows: write fails the push with `PROMOTE_TOKEN lacks Workflows: write`.

## Main protection

Set once by hand, so a push to `main` needs green checks.

1. Settings > Branches > Add branch protection rule, pattern `main`.
2. Require status checks to pass before merging: `build-and-test (ubuntu-latest)`, `build-and-test (windows-latest)`, `build-and-test (macos-latest)`. Add `promote` never: it runs while pushing, so requiring it deadlocks.
3. Leave Require a pull request off (it would refuse the token push) and Require branches to be up to date off.
4. Turn Do not allow bypassing the above settings on, so nobody (admin included) pushes an unchecked commit to `main`. The token push passes because the pushed commit already holds the three required checks from the `staging` run.
5. Leave force pushes and deletions blocked.
6. Settings > Environments > github-pages > Deployment branches: add `staging` next to `main`. Without it the Pages deploy of a `staging` run is rejected after promotion.
7. Check: pushing a commit without checks to `main` is refused with `Required status check "build-and-test (ubuntu-latest)" is expected`, and the next `staging` push still promotes.
