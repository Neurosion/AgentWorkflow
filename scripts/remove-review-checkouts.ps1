<#
.SYNOPSIS
  Removes the review checkouts agents/worktrees/rv-<Id> and rv-<Id>.* of a work item.
.DESCRIPTION
  Only paths under <Repo>/agents/worktrees/ are considered. A clean checkout (git status --porcelain empty; ignored files
  such as .scratch/, bin and obj do not count) is removed with the plain `git worktree remove`. A dirty one is kept and
  named on stderr. Exit 0 when nothing is left to remove or all were removed; exit 1 when any was kept or failed.
  -EmitFlags: each kept checkout also becomes one flag entry in {"items":[...]} on stdout (nothing when none kept), and the
  exit is 0.
.EXAMPLE
  ./scripts/remove-review-checkouts.ps1 -Repo . -Id AGENTWF-US-365.cleanup
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repo,
    [Parameter(Mandatory)][string]$Id,
    [switch]$EmitFlags
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
. (Join-Path $PSScriptRoot 'cleanup-flags.ps1')
if ($Id -match '\.\.|[/\\]') { [Console]::Error.WriteLine("refused -Id '$Id': path separators and '..' are not allowed"); exit 1 }
$repoPath = (git -C $Repo rev-parse --show-toplevel).Trim()
$root = ((Join-Path $repoPath 'agents/worktrees') -replace '\\', '/').TrimEnd('/') + '/'
$exact = "rv-$Id"
$prefix = "rv-$Id."
$problems = 0
$flags = [System.Collections.Generic.List[object]]::new()

function Keep($name, $reason, $rule) {
    $script:problems++
    [Console]::Error.WriteLine("kept agents/worktrees/$name for ${Id}: $reason")
    $flags.Add((New-CleanupFlag "agents/worktrees/$name" $reason $rule "Review checkout for $Id. Remove it by hand once it is resolved."))
}

$entries = (git -C $repoPath worktree list --porcelain) -join "`n" -split "`n`n"
foreach ($e in $entries) {
    $path = (($e -split "`n") | Where-Object { $_ -like 'worktree *' }) -replace '^worktree ', ''
    if (-not $path) { continue }
    $normalized = $path -replace '\\', '/'
    if (-not $normalized.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { continue }
    $name = Split-Path $path -Leaf
    if (-not ($name -eq $exact -or $name.StartsWith($prefix, [StringComparison]::Ordinal))) { continue }
    $dirty = @(git -C $path status --porcelain)
    if ($LASTEXITCODE -ne 0) { Keep $name 'git status failed' 'git-status-failed'; continue }
    if ($dirty.Count -gt 0) { Keep $name 'uncommitted changes' 'uncommitted-changes'; continue }
    git -C $repoPath worktree remove $path
    if ($LASTEXITCODE -ne 0) { Keep $name 'worktree remove failed' 'worktree-remove-failed'; continue }
    if ($EmitFlags) { [Console]::Error.WriteLine("removed agents/worktrees/$name") } else { Write-Host "removed agents/worktrees/$name" }
}
git -C $repoPath worktree prune
if ($EmitFlags) { Write-CleanupFlags $flags; exit 0 }
if ($problems -gt 0) { exit 1 }
exit 0
