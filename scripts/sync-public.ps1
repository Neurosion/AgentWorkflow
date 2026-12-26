<#
.SYNOPSIS
  Publishes Source's tree as one new commit on the history-free Target branch. Never pushes.
.DESCRIPTION
  Makes one commit on Target whose tree equals Source's tree and whose only parent is Target's tip, so no Source
  commit becomes an ancestor of Target. Uses `git commit-tree` and `git update-ref`; no working tree is touched.
  Refuses (exit 1, nothing written) when:
    - Target is checked out in any worktree;
    - a tracked path in Source's full tree matches the denylist;
    - there is no sync point (Synced-From trailer on Target's tip, else -Since);
    - the sync point is not an ancestor of Source.
  Equal trees: exits 0 with a message. The commit body lists the subjects of non-merge Source commits since the
  sync point, oldest first, plus the trailer `Synced-From: <full Source sha>`.
  Denylist (case-insensitive, any depth):
    - basename `.env`, `.env.*` or `*.env`, unless the path starts with `samples/`
    - `*.pfx`, `*.key`, `*.pem`, `*.p12`, `*.pkcs12`, `*.jks`, `*.kdbx`, `*.tfvars`, `*.keystore`, `id_rsa`, `id_ed25519`, `id_ecdsa`, `id_dsa`
    - `.npmrc`, `.netrc`, `.pgpass`, `credentials.json`, `secrets.json`, `appsettings.*.json` (plain `appsettings.json` is allowed)
    - any path segment `.agentworkflow`
    - `.claude/settings.local.json` at any depth
    - any path segment starting `.scratch`
.EXAMPLE
  ./scripts/sync-public.ps1 -Since <main sha>   # first run; later runs read the trailer
  git push origin public-release:staging      # printed by the script, run by a human
.NOTES
  -Since is the Source commit whose tree equals the Target tip. Find it:
    git rev-parse public-release^{tree}
    git log main --format='%H %T'      # the line whose tree matches is the sync point
#>
[CmdletBinding()]
param(
    [string]$Source = 'main',
    [string]$Target = 'public-release',
    [string]$Since,
    [string]$Repo = (Get-Location).Path
)

function Fail([string]$message) { [Console]::Error.WriteLine($message); exit 1 }

# A value starting with '-' would be read by git as an option.
foreach ($pair in @(@('-Source', $Source), @('-Target', $Target), @('-Since', $Since), @('-Repo', $Repo))) {
    if ($pair[1] -and $pair[1].StartsWith('-')) { Fail "$($pair[0]) value '$($pair[1])' must not start with '-'" }
}

function Test-Denied([string]$path) {
    $segments = $path -split '/'
    $base = $segments[-1]
    $isEnv = ($base -like '*.env' -or $base -like '.env.*')
    if ($isEnv -and $path -notlike 'samples/*') { return $true }
    foreach ($pattern in '*.pfx', '*.key', '*.pem', '*.p12', '*.pkcs12', '*.jks', '*.kdbx', '*.tfvars', '*.keystore', 'appsettings.*.json') { if ($base -like $pattern) { return $true } }
    foreach ($name in 'id_rsa', 'id_ed25519', 'id_ecdsa', 'id_dsa', '.npmrc', '.netrc', '.pgpass', 'credentials.json', 'secrets.json') { if ($base -ieq $name) { return $true } }
    if ($segments -contains '.agentworkflow') { return $true }
    if ($path -ieq '.claude/settings.local.json' -or $path -like '*/.claude/settings.local.json') { return $true }
    foreach ($s in $segments) { if ($s -like '.scratch*') { return $true } }
    return $false
}

$sourceSha = (git -C $Repo rev-parse --verify --quiet "$Source^{commit}")
if ($LASTEXITCODE -ne 0 -or -not $sourceSha) { Fail "Source '$Source' is not a commit" }
$targetSha = (git -C $Repo rev-parse --verify --quiet "refs/heads/$Target")
if ($LASTEXITCODE -ne 0 -or -not $targetSha) { Fail "Target branch '$Target' not found" }

# Target checked out anywhere (clean or dirty) would have its ref moved under it.
foreach ($line in @(git -C $Repo worktree list --porcelain)) {
    if ($line -eq "branch refs/heads/$Target") {
        $where = $path
        Fail "Target '$Target' is checked out in worktree '$where'; remove or switch it first"
    }
    if ($line -like 'worktree *') { $path = $line.Substring(9) }
}

# Gate: the full Source tree, before any object is written.
# -z: NUL-separated, never C-quoted, so a quote or control character in a name cannot hide its basename.
$listing = (@(git -C $Repo ls-tree -r -z --name-only $sourceSha) -join "`n")
if ($LASTEXITCODE -ne 0) { Fail "git ls-tree failed for '$Source'" }
$offending = @($listing -split "`0" | Where-Object { $_ -ne '' -and (Test-Denied $_) })
if ($offending.Count -gt 0) {
    Fail ("Refused: denylisted tracked paths in ${Source}:`n" + (($offending | ForEach-Object { "  $_" }) -join "`n"))
}

$sourceTree = (git -C $Repo rev-parse "$sourceSha^{tree}")
$targetTree = (git -C $Repo rev-parse "$targetSha^{tree}")
if ($sourceTree -eq $targetTree) {
    Write-Output "Trees are equal: $Target already matches $Source. Nothing to do."
    exit 0
}

$syncPoint = $null
$tipMessage = @(git -C $Repo log -1 --format=%B $targetSha)
foreach ($l in $tipMessage) {
    if ($l -match '^Synced-From:\s*([0-9a-f]{40})\s*$') { $syncPoint = $Matches[1] }
}
if (-not $syncPoint) {
    if (-not $Since) { Fail "No Synced-From trailer on '$Target' tip: pass -Since <$Source sha> for the first sync" }
    $syncPoint = (git -C $Repo rev-parse --verify --quiet "$Since^{commit}")
    if ($LASTEXITCODE -ne 0 -or -not $syncPoint) { Fail "-Since '$Since' is not a commit" }
}

git -C $Repo merge-base --is-ancestor $syncPoint $sourceSha
if ($LASTEXITCODE -ne 0) { Fail "Sync point $syncPoint is not an ancestor of '$Source'" }

$subjects = @(git -C $Repo log --no-merges --reverse --format=%s "$syncPoint..$sourceSha")
$short = (git -C $Repo rev-parse --short $sourceSha)
$messageArgs = @('-m', "sync: publish $short")
if ($subjects.Count -gt 0) { $messageArgs += @('-m', ($subjects -join "`n")) }
$messageArgs += @('-m', "Synced-From: $sourceSha")

$new = (git -C $Repo commit-tree $sourceTree -p $targetSha @messageArgs)
if ($LASTEXITCODE -ne 0 -or -not $new) { Fail 'git commit-tree failed' }
git -C $Repo update-ref "refs/heads/$Target" $new $targetSha
if ($LASTEXITCODE -ne 0) { Fail "git update-ref failed; '$Target' unchanged" }

Write-Output "Synced ${Target}: $new (tree of $Source $short)"
Write-Output "git push origin ${Target}:staging"
exit 0
