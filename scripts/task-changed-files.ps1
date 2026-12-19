<#
.SYNOPSIS
  Lists the files a task branch changed itself: paths in main...HEAD that also differ in <dep>...HEAD for every existing dependency branch.
.DESCRIPTION
  A path equal to a commit contained from a depends-on sibling is inherited, not the task's own change.
  <dep>...HEAD diffs from merge-base(dep tip, HEAD), so sibling commits made after the task branched or merged are ignored.
  Only the named dependency branches are subtracted; any other merged branch keeps its files in the set.
  A missing dependency branch is skipped, so its files count as own (fail closed). Any git error exits non-zero.
  Output: one path per line, unique, ordinal-sorted.
.PARAMETER Deps
  Comma list of dependency branch names; empty or omitted for none.
.EXAMPLE
  ./scripts/task-changed-files.ps1 -Worktree agents/worktrees/T2 -Base main -Deps "task/T1"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Worktree,
    [Parameter(Mandatory)][string]$Base,
    [AllowEmptyString()][string]$Deps = ''
)

$ErrorActionPreference = 'Stop'
$utf8 = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = $utf8
$OutputEncoding = $utf8
$namePattern = '^[A-Za-z0-9][A-Za-z0-9/_.-]*$'

function Stop-Script([string]$Message) { [Console]::Error.WriteLine($Message); exit 1 }

function Get-DiffPaths([string]$Ref) {
    $gitArgs = @('-C', $Worktree, '-c', 'core.quotepath=off', 'diff', '--name-only', '--no-renames', "refs/heads/$Ref...HEAD", '--')
    $lines = @(& git @gitArgs)
    if ($LASTEXITCODE -ne 0) { Stop-Script "git diff refs/heads/$Ref...HEAD failed (exit $LASTEXITCODE)" }
    return @($lines | Where-Object { $_ -ne '' })
}

function Test-Branch([string]$Name) {
    $gitArgs = @('-C', $Worktree, 'rev-parse', '--verify', '--quiet', "refs/heads/$Name")
    $null = & git @gitArgs
    return $LASTEXITCODE -eq 0
}

if ($Base -notmatch $namePattern) { Stop-Script "refused -Base '$Base'" }
$depNames = @($Deps -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' })
foreach ($d in $depNames) {
    if ($d -notmatch $namePattern -or $d -match '\.\.') { Stop-Script "refused dep '$d': not a branch name" }
}

$own = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($p in Get-DiffPaths $Base) { $null = $own.Add($p) }
foreach ($d in $depNames) {
    if (-not (Test-Branch $d)) { continue }
    $inDep = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($p in Get-DiffPaths $d) { $null = $inDep.Add($p) }
    $own.IntersectWith($inDep)
}

$sorted = [string[]]$own
[Array]::Sort($sorted, [StringComparer]::Ordinal)
if ($sorted.Count -gt 0) { [Console]::Out.Write(($sorted -join "`n") + "`n") }
exit 0
