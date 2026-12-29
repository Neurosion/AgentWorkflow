<#
.SYNOPSIS
  Lists the files a task branch changed itself: against what it inherited from the story branch, else main...HEAD minus dependency branches.
.DESCRIPTION
  With -Story naming an existing branch: the paths that differ between HEAD and the inherited tree, which is the merge
  of every merge base of Base and HEAD and of Story and HEAD. Base...HEAD and -Deps are not used. A dependency that is
  missing from the story branch has its files listed as own.
  Otherwise: paths in Base...HEAD that also differ in <dep>...HEAD for every existing dependency branch.
  A path equal to a commit contained from a depends-on sibling is inherited, not the task's own change.
  <dep>...HEAD diffs from merge-base(dep tip, HEAD), so sibling commits made after the task branched or merged are ignored.
  Only the named dependency branches are subtracted; any other merged branch keeps its files in the set.
  A missing dependency branch is skipped, so its files count as own (fail closed). Any git error exits non-zero.
  Output: one path per line, unique, ordinal-sorted.
.PARAMETER Story
  Story branch name; empty, omitted or missing for the Base and Deps rule.
.PARAMETER Deps
  Comma list of dependency branch names; empty or omitted for none.
.EXAMPLE
  ./scripts/task-changed-files.ps1 -Worktree agents/worktrees/T2 -Base main -Deps "task/T1"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Worktree,
    [Parameter(Mandatory)][string]$Base,
    [AllowEmptyString()][string]$Deps = '',
    [AllowEmptyString()][string]$Story = ''
)

$ErrorActionPreference = 'Stop'
$utf8 = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = $utf8
$OutputEncoding = $utf8
$namePattern = '^[A-Za-z0-9][A-Za-z0-9/_.-]*$'

function Stop-Script([string]$Message) { [Console]::Error.WriteLine($Message); exit 1 }

function Get-DiffPaths([string[]]$Revisions) {
    $gitArgs = @('-C', $Worktree, '-c', 'core.quotepath=off', 'diff', '--name-only', '--no-renames') + $Revisions + @('--')
    $lines = @(& git @gitArgs)
    if ($LASTEXITCODE -ne 0) { Stop-Script "git diff $Revisions failed (exit $LASTEXITCODE)" }
    return @($lines | Where-Object { $_ -ne '' })
}

function Test-Branch([string]$Name) {
    $gitArgs = @('-C', $Worktree, 'rev-parse', '--verify', '--quiet', "refs/heads/$Name")
    $null = & git @gitArgs
    if ($LASTEXITCODE -notin 0, 1) { Stop-Script "git rev-parse refs/heads/$Name failed (exit $LASTEXITCODE)" }
    return $LASTEXITCODE -eq 0
}

function Get-MergeBases([string]$Branch) {
    $gitArgs = @('-C', $Worktree, 'merge-base', '--all', "refs/heads/$Branch", 'HEAD')
    $commits = @(& git @gitArgs)
    if ($LASTEXITCODE -ne 0) { Stop-Script "git merge-base refs/heads/$Branch HEAD failed (exit $LASTEXITCODE)" }
    return $commits
}

# Each step is committed so the next merge finds its own merge base. The identity is fixed: the caller's may be unset.
# Exit 1 is a conflict and still writes a tree. A text conflict leaves markers, so a resolved file counts as own.
# A binary or modify/delete conflict keeps one side, so a resolution equal to that side is not listed.
function Get-InheritedCommit {
    $bases = @(@(Get-MergeBases $Base) + @(Get-MergeBases $Story) | Select-Object -Unique)
    $inherited = $bases[0]
    foreach ($next in $bases | Select-Object -Skip 1) {
        $gitArgs = @('-C', $Worktree, 'merge-tree', '--write-tree', $inherited, $next)
        $lines = @(& git @gitArgs)
        if ($LASTEXITCODE -notin 0, 1) { Stop-Script "git merge-tree failed (exit $LASTEXITCODE)" }
        $gitArgs = @('-C', $Worktree, '-c', 'user.name=task-changed-files', '-c', 'user.email=task-changed-files@localhost',
            'commit-tree', $lines[0], '-p', $inherited, '-p', $next, '-m', 'inherited')
        $inherited = & git @gitArgs
        if ($LASTEXITCODE -ne 0) { Stop-Script "git commit-tree failed (exit $LASTEXITCODE)" }
    }
    return $inherited
}

if ($Base -notmatch $namePattern) { Stop-Script "refused -Base '$Base'" }
if ($Story -ne '' -and ($Story -notmatch $namePattern -or $Story -match '\.\.')) { Stop-Script "refused -Story '$Story': not a branch name" }
$depNames = @($Deps -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' })
foreach ($d in $depNames) {
    if ($d -notmatch $namePattern -or $d -match '\.\.') { Stop-Script "refused dep '$d': not a branch name" }
}

$own = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
if ($Story -ne '' -and (Test-Branch $Story)) {
    foreach ($p in Get-DiffPaths (Get-InheritedCommit), 'HEAD') { $null = $own.Add($p) }
}
else {
    foreach ($p in Get-DiffPaths "refs/heads/$Base...HEAD") { $null = $own.Add($p) }
    foreach ($d in $depNames) {
        if (-not (Test-Branch $d)) { continue }
        $inDep = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($p in Get-DiffPaths "refs/heads/$d...HEAD") { $null = $inDep.Add($p) }
        $own.IntersectWith($inDep)
    }
}

$sorted = [string[]]$own
[Array]::Sort($sorted, [StringComparer]::Ordinal)
if ($sorted.Count -gt 0) { [Console]::Out.Write(($sorted -join "`n") + "`n") }
exit 0
