<#
.SYNOPSIS
  Removes finished agent worktrees and their branches for the given work-item IDs.
.DESCRIPTION
  Dry run by default; -Apply executes. Per worktree under agents/worktrees whose name is an -Id (exact, a glob, or <id>.<suffix>):
  removed only if it has no unsaved changes, no untracked files and no ignored files beyond build output (bin, obj,
  node_modules), .scratch, artifacts and .agentworkflow, and its branch is merged into -Into. Merged = tip is an ancestor of
  -Into, or every commit is patch-equivalent on -Into (git cherry) and merging the branch adds nothing (git merge-tree).
  The branch is then force-deleted, only after that proof (a plain delete refuses when the tip is not an ancestor). Also deletes
  leftover branches matching the IDs (agents/worktrees/<ID>, task/<ID>*, tmp/<ID>*, merge/<ID>*) that are merged. Never touches
  the main tree, detached worktrees or unmerged work: those are listed as SKIP.
  -KeepUnmergedBranch: a clean copy with commits not on -Into loses its folder and keeps its branch (obsolete work).
  -EmitFlags: stdout holds only {"items":[flag...]} (one entry per kept copy) or nothing; progress goes to stderr; exit 0
  when the cleanup ran, with or without kept copies. A dry run never emits.
.EXAMPLE
  ./scripts/clean-merged-worktrees.ps1 -Id 'PROJ-120','PROJ-121'          # preview
  ./scripts/clean-merged-worktrees.ps1 -Id 'PROJ-120','PROJ-121' -Apply   # do it
#>
# Worktree cleanup helper.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$Id,
    [string]$Into = 'main',
    [switch]$Apply,
    [switch]$Fetch,
    [switch]$KeepUnmergedBranch,
    [switch]$EmitFlags
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
. (Join-Path $PSScriptRoot 'cleanup-flags.ps1')
$Id = $Id | ForEach-Object { $_ -split ',' } | Where-Object { $_ }   # -File passes 'a','b' as one comma string
$ids = @($Id | ForEach-Object { $_.TrimEnd('.') } | Where-Object { $_ })
$repo = (git -C $PSScriptRoot rev-parse --show-toplevel).Trim()
$root = (Join-Path $repo 'agents/worktrees') -replace '\\', '/'
$git = { git -C $repo @args }
# Exact id (or glob) or <id>.<suffix>; S-1 never matches S-10.
$isMine = { param($name) [bool]($ids | Where-Object { $name -like $_ -or $name.StartsWith("$_.", [StringComparison]::OrdinalIgnoreCase) }) }
$idText = $Id -join ','

$mergeTarget = $Into
$actions = 0; $skips = 0; $fails = 0
$flags = [System.Collections.Generic.List[object]]::new()

# Without -EmitFlags stdout carries the log; with it stdout is reserved for the JSON.
function Say($message) { if ($EmitFlags) { [Console]::Error.WriteLine($message) } else { Write-Host $message } }
function Finish {
    if ($EmitFlags) { if ($Apply) { Write-CleanupFlags $flags }; exit 0 }
}
function Abort($reason) {
    Say "ABORT $reason Nothing changed."
    if ($EmitFlags) {
        Write-CleanupFlags @(New-CleanupFlag 'worktrees' "cleanup did not run: $reason" 'cleanup-aborted' "Rerun scripts/clean-merged-worktrees.ps1 -Id $idText -Apply after fixing it.")
        exit 0
    }
    exit 1
}

if ($Fetch) {
    & $git fetch origin
    if ($LASTEXITCODE -ne 0) { Abort 'git fetch origin failed.' }
    & $git show-ref --verify --quiet "refs/remotes/origin/$Into"
    if ($LASTEXITCODE -eq 0) { $mergeTarget = "origin/$Into" }
}
Say "merge target: $mergeTarget"

$targetTree = (& $git rev-parse "$mergeTarget^{tree}" 2>$null | Select-Object -First 1)
function Merged($ref) {
    & $git merge-base --is-ancestor $ref $mergeTarget 2>$null
    if ($LASTEXITCODE -eq 0) { return $true }
    # Not an ancestor: merged when every commit has a patch-equivalent on the target and merging adds nothing.
    $cherry = @(& $git cherry $mergeTarget $ref 2>$null)
    if ($LASTEXITCODE -ne 0 -or @($cherry | Where-Object { $_ -like '+*' }).Count -gt 0) { return $false }
    $tree = @(& $git merge-tree --write-tree $mergeTarget $ref 2>$null)
    $LASTEXITCODE -eq 0 -and $tree.Count -gt 0 -and "$($tree[0])".Trim() -eq $targetTree
}
function Ahead($ref) { @(& $git rev-list "$mergeTarget..$ref" 2>$null).Count }
# Under -Apply a kept or failed item goes to stderr so the engine's command-failed result carries it into unfired.
function Note($message) { if ($Apply -or $EmitFlags) { [Console]::Error.WriteLine($message) } else { Write-Host $message } }
function Keep($copy, $message, $reason, $rule, $detail) {
    $script:skips++
    Note $message
    $rerun = "Rerun scripts/clean-merged-worktrees.ps1 -Id $idText -Apply once it is resolved."
    $flags.Add((New-CleanupFlag $copy $reason $rule ((@($detail, $rerun) | Where-Object { $_ }) -join ' ')))
}
function Act($label, [scriptblock]$do) {
    $script:actions++
    if ($Apply) { Say "DO   $label"; & $do } else { Say "PLAN $label" }
}

$entries = (& $git worktree list --porcelain) -join "`n" -split "`n`n"
$mainPath = (($entries[0] -split "`n") | Where-Object { $_ -like 'worktree *' }) -replace '^worktree ', ''
$mainHead = (git -C $mainPath rev-parse --abbrev-ref HEAD).Trim()
if ($mainHead -ne $Into) { Abort "main tree HEAD is '$mainHead', expected '$Into'." }

# Build output, scratch and tool folders are regenerable; any other ignored file blocks removal.
$removableIgnored = '^!! ((.*/)?(bin|obj|node_modules|\.scratch)|artifacts|\.agentworkflow)/$'

# Splits `status --porcelain -z --ignored` into tracked-change, untracked and ignored paths.
function Get-CopyStatus($path) {
    $raw = (git -C $path -c core.quotepath=off status --porcelain=v1 -z --ignored) -join ''
    if ($LASTEXITCODE -ne 0) { return $null }
    $tracked = @(); $untracked = @(); $ignored = @()
    $fields = $raw -split "`0"
    for ($i = 0; $i -lt $fields.Count; $i++) {
        $f = $fields[$i]
        if ($f.Length -lt 4) { continue }
        $code = $f.Substring(0, 2); $file = $f.Substring(3)
        if ($code -match '[RC]') { $i++ }   # rename/copy carries the source as the next field
        if ($code -eq '??') { $untracked += $file } elseif ($code -eq '!!') { $ignored += $file } else { $tracked += $file }
    }
    [pscustomobject]@{ Tracked = $tracked; Untracked = $untracked; Ignored = $ignored }
}

# 1. worktrees
foreach ($e in $entries) {
    $path = ($e -split "`n" | Where-Object { $_ -like 'worktree *' }) -replace '^worktree ', ''
    if (-not $path -or -not ($path -replace '\\', '/').StartsWith($root + '/')) { continue }
    $name = Split-Path $path -Leaf
    if (-not (& $isMine $name)) { continue }
    $copy = "agents/worktrees/$name"
    $branch = ($e -split "`n" | Where-Object { $_ -like 'branch *' }) -replace '^branch refs/heads/', ''
    if (-not $branch) { Keep $copy "SKIP $name (detached HEAD)" 'detached HEAD' 'detached-head' 'The copy has no branch to judge.'; continue }
    $status = Get-CopyStatus $path
    if (-not $status) { Keep $copy "SKIP $name (git status failed)" 'git status failed' 'git-status-failed' $null; continue }
    if ($status.Tracked.Count -gt 0) {
        Keep $copy "SKIP $name (uncommitted changes)" 'unsaved changes to tracked files' 'unsaved-changes' "Branch $branch has unsaved changes to: $($status.Tracked -join ', '). Commit or discard them."
        continue
    }
    if ($status.Untracked.Count -gt 0) {
        $names = $status.Untracked -join ', '
        Keep $copy "SKIP $name (uncommitted changes)" "untracked files: $names" 'untracked-files' "Branch $branch has untracked files. Commit or delete them."
        continue
    }
    $unexpected = @($status.Ignored | Where-Object { "!! $_" -notmatch $removableIgnored })
    if ($unexpected.Count -gt 0) {
        $names = $unexpected -join ', '
        Keep $copy "SKIP $name (ignored files present: !! $($unexpected -join ', !! '))" "ignored files present: $names" 'ignored-files' "Branch $branch has ignored files that cleanup does not treat as disposable."
        continue
    }
    $keepBranch = $false
    if (-not (Merged $branch)) {
        if ($KeepUnmergedBranch) { $keepBranch = $true }
        else {
            Keep $copy "SKIP $name ($branch not merged into $mergeTarget)" "unmerged commits on $branch" 'unmerged-commits' "$(Ahead $branch) commit(s) on $branch are not on $mergeTarget."
            continue
        }
    }
    $label = if ($keepBranch) { "remove worktree $name (keep branch $branch)" } else { "remove worktree $name + branch $branch" }
    Act $label {
        & $git worktree remove $path
        if ($LASTEXITCODE -ne 0) {
            $script:fails++; Note "FAILED worktree remove $name"
            $flags.Add((New-CleanupFlag $copy 'worktree remove failed' 'worktree-remove-failed' "Branch $branch was not deleted. Rerun scripts/clean-merged-worktrees.ps1 -Id $idText -Apply after fixing it."))
            return
        }
        if ($keepBranch) { Say "KEEP branch $branch ($(Ahead $branch) commit(s) not on $mergeTarget)"; return }
        $null = git -C $mainPath branch -D $branch 2>&1
        if ($LASTEXITCODE -ne 0) {
            $script:fails++; Note "FAILED branch -D $branch"
            $flags.Add((New-CleanupFlag $copy 'branch delete failed' 'branch-delete-failed' "The folder is gone; branch $branch is still there."))
        }
    }
}

# 2. leftover branches (no worktree)
$checkedOut = (& $git worktree list --porcelain) | Where-Object { $_ -like 'branch *' } | ForEach-Object { $_ -replace '^branch refs/heads/', '' }
foreach ($b in (& $git for-each-ref --format='%(refname:short)' refs/heads)) {
    $leaf = $b -replace '^(agents/worktrees|task|tmp|merge)/', ''
    if ($leaf -eq $b -or $b -eq $Into -or $checkedOut -contains $b) { continue }
    if (-not (& $isMine $leaf) -and -not (& $isMine ($leaf -replace '^US-', 'PROJ-'))) { continue }
    if (-not (Merged $b)) {
        if ($KeepUnmergedBranch) { Say "KEEP branch $b ($(Ahead $b) commit(s) not on $mergeTarget)"; continue }
        Keep "branch $b" "SKIP branch $b (not merged into $mergeTarget)" "unmerged commits on $b" 'unmerged-commits' "$(Ahead $b) commit(s) on $b are not on $mergeTarget."
        continue
    }
    Act "delete branch $b" {
        $null = git -C $mainPath branch -D $b 2>&1
        if ($LASTEXITCODE -ne 0) {
            $script:fails++; Note "FAILED branch -D $b"
            $flags.Add((New-CleanupFlag "branch $b" 'branch delete failed' 'branch-delete-failed' $null))
        }
    }
}

if ($Apply) { & $git worktree prune }
else { Say "`nDry run. Re-run with -Apply." }
Say "summary: $(if ($Apply) { 'DO' } else { 'PLAN' }) $actions, SKIP $skips, FAILED $fails"
Finish
if ($Apply -and ($skips + $fails) -gt 0) { exit 1 }
