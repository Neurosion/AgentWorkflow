<#
.SYNOPSIS
  Removes finished agent worktrees and their branches for the given work-item IDs.
.DESCRIPTION
  Dry run by default; -Apply executes. Per worktree under agents/worktrees whose name matches an -Id glob:
  removed only if its tree is clean and its branch tip is an ancestor of -Into. Then deletes the branch.
  Also deletes leftover branches matching the IDs (agents/worktrees/<ID>, task/<ID>*, tmp/<ID>*, merge/<ID>*)
  that are merged into -Into. Never touches the main tree, detached worktrees or unmerged work: those are listed as SKIP.
.EXAMPLE
  ./scripts/clean-merged-worktrees.ps1 -Id 'PROJ-120*','PROJ-121*'          # preview
  ./scripts/clean-merged-worktrees.ps1 -Id 'PROJ-120*','PROJ-121*' -Apply   # do it
#>
# Worktree cleanup helper.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$Id,
    [string]$Into = 'main',
    [switch]$Apply,
    [switch]$Fetch
)

$ErrorActionPreference = 'Stop'
$Id = $Id | ForEach-Object { $_ -split ',' } | Where-Object { $_ }   # -File passes 'a','b' as one comma string
$repo = (git -C $PSScriptRoot rev-parse --show-toplevel).Trim()
$root = (Join-Path $repo 'agents/worktrees') -replace '\\', '/'
$git = { git -C $repo @args }
$isMine = { param($name) [bool]($Id | Where-Object { $name -like $_ -or $name -like "$_*" }) }

$mergeTarget = $Into
$actions = 0; $skips = 0; $fails = 0
if ($Fetch) {
    & $git fetch origin
    if ($LASTEXITCODE -ne 0) { Write-Host "ABORT git fetch origin failed. Nothing changed."; exit 1 }
    & $git show-ref --verify --quiet "refs/remotes/origin/$Into"
    if ($LASTEXITCODE -eq 0) { $mergeTarget = "origin/$Into" }
}
Write-Host "merge target: $mergeTarget"

function Merged($ref) { & $git merge-base --is-ancestor $ref $mergeTarget 2>$null; $LASTEXITCODE -eq 0 }
# Under -Apply a kept or failed item goes to stderr so the engine's command-failed result carries it into unfired.
function Note($message) { if ($Apply) { [Console]::Error.WriteLine($message) } else { Write-Host $message } }
function Act($label, [scriptblock]$do) {
    $script:actions++
    if ($Apply) { Write-Host "DO   $label"; & $do } else { Write-Host "PLAN $label" }
}

$entries = (& $git worktree list --porcelain) -join "`n" -split "`n`n"
$mainPath = (($entries[0] -split "`n") | Where-Object { $_ -like 'worktree *' }) -replace '^worktree ', ''
$mainHead = (git -C $mainPath rev-parse --abbrev-ref HEAD).Trim()
if ($mainHead -ne $Into) { Write-Host "ABORT main tree HEAD is '$mainHead', expected '$Into'. Nothing changed."; exit 1 }

# 1. worktrees
foreach ($e in $entries) {
    $path = ($e -split "`n" | Where-Object { $_ -like 'worktree *' }) -replace '^worktree ', ''
    if (-not $path -or -not ($path -replace '\\', '/').StartsWith($root + '/')) { continue }
    $name = Split-Path $path -Leaf
    if (-not (& $isMine $name)) { continue }
    $branch = ($e -split "`n" | Where-Object { $_ -like 'branch *' }) -replace '^branch refs/heads/', ''
    if (-not $branch) { $skips++; Note "SKIP $name (detached HEAD)"; continue }
    if (git -C $path status --porcelain) { $skips++; Note "SKIP $name (uncommitted changes)"; continue }
    $ignored = @(git -C $path status --ignored --porcelain)
    if ($LASTEXITCODE -ne 0) { $skips++; Note "SKIP $name (git status failed)"; continue }
    # Build output (bin/, obj/, node_modules/) and .scratch/ is regenerable; any other ignored file blocks removal.
    $unexpected = @($ignored | Where-Object { $_ -like '!! *' -and $_ -notmatch '^!! (.*/)?(bin|obj|node_modules|\.scratch)/$' })
    if ($unexpected.Count -gt 0) { $skips++; Note "SKIP $name (ignored files present: $($unexpected -join ', '))"; continue }
    if (-not (Merged $branch)) { $skips++; Note "SKIP $name ($branch not merged into $mergeTarget)"; continue }
    Act "remove worktree $name + branch $branch" {
        & $git worktree remove $path
        if ($LASTEXITCODE -ne 0) { $script:fails++; Note "FAILED worktree remove $name"; return }
        git -C $mainPath branch -d $branch
        if ($LASTEXITCODE -ne 0) { $script:fails++; Note "FAILED branch -d $branch" }
    }
}

# 2. leftover branches (no worktree)
$checkedOut = (& $git worktree list --porcelain) | Where-Object { $_ -like 'branch *' } | ForEach-Object { $_ -replace '^branch refs/heads/', '' }
foreach ($b in (& $git for-each-ref --format='%(refname:short)' refs/heads)) {
    $leaf = $b -replace '^(agents/worktrees|task|tmp|merge)/', ''
    if ($leaf -eq $b -or $b -eq $Into -or $checkedOut -contains $b) { continue }
    if (-not (& $isMine $leaf) -and -not (& $isMine ($leaf -replace '^US-', 'PROJ-'))) { continue }
    if (-not (Merged $b)) { $skips++; Note "SKIP branch $b (not merged into $mergeTarget)"; continue }
    Act "delete branch $b" { git -C $mainPath branch -d $b; if ($LASTEXITCODE -ne 0) { $script:fails++; Note "FAILED branch -d $b" } }
}

if ($Apply) { & $git worktree prune }
elseif (-not $Apply) { Write-Host "`nDry run. Re-run with -Apply." }
Write-Host "summary: $(if ($Apply) { 'DO' } else { 'PLAN' }) $actions, SKIP $skips, FAILED $fails"
if ($Apply -and ($skips + $fails) -gt 0) { exit 1 }
