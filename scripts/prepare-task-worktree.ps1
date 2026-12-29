<#
.SYNOPSIS
  Claim step of a task: brings finished same-story dependencies into the story branch, then opens or updates the task worktree from it.
.DESCRIPTION
  A dependency is of the same story when its branch starts with <ParentBranch>. or <ParentBranch>-T; any other must already be on Base.
  Same-story dependencies the story branch lacks are merged into it under the rules of merge-task.ps1.
  A new task branch starts at the story tip, or at Base when there is no story branch.
  An existing worktree must have its task branch checked out; another branch or a detached HEAD refuses the claim before anything changes.
  A clean worktree then takes in the story branch, and Base when a dependency is of another story or a merge was refused and there is no story branch.
  A conflict there leaves the markers and exits 0. A worktree with a merge in progress is left as it is; so is a dirty one, unless it lacks the code
  a refused merge ran against, which refuses the claim.
  Exit 1 refuses the claim, with the reason on stderr in under 1 KiB. Main and the remote are never written.
.PARAMETER Deps
  Comma list of dependency branch names; empty or omitted for none. A branch that no longer exists counts as landed.
.EXAMPLE
  ./scripts/prepare-task-worktree.ps1 -Repo . -Branch task/S-1.c -Worktree agents/worktrees/S-1.c -ParentBranch task/S-1 -Story agents/worktrees/S-1 -Base main -Deps task/S-1.a
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repo,
    [Parameter(Mandatory)][string]$Branch,
    [Parameter(Mandatory)][string]$Worktree,
    [Parameter(Mandatory)][string]$ParentBranch,
    [Parameter(Mandatory)][string]$Story,
    [Parameter(Mandatory)][string]$Base,
    [AllowEmptyString()][string]$Deps = '',
    [int]$LockWaitSeconds,
    [int]$SuiteLimitSeconds,
    [string]$SuiteCommand
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
# The engine keeps the last 1024 characters of stderr.
$reasonBytes = 1000
$itemChars = 200

function Get-ByteCount([string]$Text) { return [Text.Encoding]::UTF8.GetByteCount($Text) }

# Text cut to a byte budget.
function Limit-Text([string]$Text, [int]$Bytes) {
    $result = $Text
    while ((Get-ByteCount $result) -gt $Bytes) { $result = $result.Substring(0, $result.Length - 1) }
    return $result
}

# "a, b and 3 more": as many of the items as fit the byte budget.
function Join-Within([string[]]$Items, [int]$Bytes) {
    $cut = @($Items | ForEach-Object { if ($_.Length -gt $itemChars) { $_.Substring(0, $itemChars) + '...' } else { $_ } })
    for ($shown = $cut.Count; $shown -ge 0; $shown--) {
        $result = ($cut | Select-Object -First $shown) -join ', '
        if ($shown -lt $cut.Count) { $result += " and $($cut.Count - $shown) more" }
        if ((Get-ByteCount $result) -le $Bytes) { return $result }
    }
    return $result
}

function Stop-Claim([string]$Reason, [string[]]$Items) {
    $text = "claim refused: $Reason"
    if ($Items) { $text += ': ' + (Join-Within $Items ($reasonBytes - (Get-ByteCount "${text}: "))) }
    [Console]::Error.WriteLine((Limit-Text $text $reasonBytes))
    exit 1
}

# Stops with exit 0 once the clean worktree has taken in the commit, or holds its conflict markers.
function Merge-IntoWorktree([string]$Directory, [string]$Commit, [string]$Name) {
    if (Test-Ancestor $Directory $Commit 'HEAD') { return }
    # Without rerere: a remembered resolution must not hide a conflict from the dev.
    $merge = Invoke-GitResult $Directory @('-c', 'rerere.enabled=false', 'merge', '--ff', '-m', "merge($(Get-ItemId $Branch)): take in $Name", $Commit)
    if ($merge.Exit -eq 0) { return }
    if (-not (Invoke-Git $Directory @('diff', '--name-only', '--diff-filter=U'))) {
        throw "git merge of $Name failed (exit $($merge.Exit)): $($merge.Err.Trim()) $($merge.Out.Trim())"
    }
    exit 0
}

try {
    $limits = @{}
    foreach ($name in 'LockWaitSeconds', 'SuiteLimitSeconds', 'SuiteCommand') {
        if ($PSBoundParameters.ContainsKey($name)) { $limits[$name] = $PSBoundParameters[$name] }
    }
    . (Join-Path $PSScriptRoot 'story-merge.ps1')
    . (Join-Path $PSScriptRoot 'git-merged.ps1')

    $dependencies = @($Deps -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    Assert-BranchName $Branch '-Branch'
    Assert-BranchName $ParentBranch '-ParentBranch'
    Assert-BranchName $Story '-Story'
    Assert-BranchName $Base '-Base'
    foreach ($d in $dependencies) { Assert-BranchName $d '-Deps' }
    if ($Story -eq $Base) { throw "refused -Story '$Story': it is the base branch" }

    $repoPath = Invoke-Git $Repo @('rev-parse', '--show-toplevel')
    $directory = [System.IO.Path]::GetFullPath($Worktree, [System.IO.Path]::GetFullPath($repoPath))
    $baseTip = Get-BranchTip $repoPath $Base
    if (-not $baseTip) { throw "there is no branch $Base" }

    $same = @()
    $other = @()
    foreach ($d in $dependencies) {
        $inStory = $d.StartsWith("$ParentBranch.", [StringComparison]::Ordinal) -or $d.StartsWith("$ParentBranch-T", [StringComparison]::Ordinal)
        if ($inStory) { $same += $d } else { $other += $d }
    }
    # A missing branch counts as landed: cleanup deletes one only after proving it merged.
    $unlanded = @($other | Where-Object { (Get-BranchTip $repoPath $_) -and -not (Test-Merged $repoPath "refs/heads/$_" "refs/heads/$Base") })
    if ($unlanded) { Stop-Claim "a dependency of another story is not on $Base yet" @($unlanded | ForEach-Object { Get-ItemId $_ }) }

    # A worktree off its task branch would take merges, and pass submit checks, on commits the task branch does not have.
    if (Test-Path -LiteralPath (Join-Path $directory '.git')) {
        $head = Invoke-GitResult $directory @('symbolic-ref', '-q', 'HEAD')
        if ($head.Exit -gt 1) { throw "git symbolic-ref failed (exit $($head.Exit)): $($head.Err.Trim())" }
        $on = $head.Out.Trim()
        if ($head.Exit -eq 1 -or $on -cne "refs/heads/$Branch") {
            $at = if ($head.Exit -eq 1) { "detached commit $(Invoke-Git $directory @('rev-parse', '--short', 'HEAD'))" }
            else { "branch $($on -replace '^refs/heads/', '')" }
            $shown = [System.IO.Path]::GetRelativePath($repoPath, $directory).Replace('\', '/')
            $rebase = if ($head.Exit -eq 1) { ' (finish or abort a rebase in progress first)' } else { '' }
            Stop-Claim "$shown is at $at, not on ${Branch}: keep any commits made there, switch back to $Branch, then claim again$rebase"
        }
    }

    $storyTip = Get-BranchTip $repoPath $Story
    $start = if ($storyTip) { $storyTip } else { $baseTip }
    $missing = @($same | Where-Object {
            $tip = Get-BranchTip $repoPath $_
            $tip -and -not (Test-Ancestor $repoPath $tip $start)
        })
    if ($missing) {
        $merge = Invoke-StoryMerge -Repo $repoPath -Story $Story -Base $Base -Branches $missing -WorktreeRoot (Split-Path $directory) @limits
        $refusal = $merge.Refusal
        if ($refusal) {
            $merging = Join-Within @($refusal.Branch -split ', ' | ForEach-Object { Get-ItemId $_ }) 300
            $what = switch ($refusal.Kind) {
                'conflict' { "merging $merging into $Story conflicts in" }
                'tests-failed' { "the test suite fails with $merging merged into $Story. Failed tests" }
                'no-test-results' { "the test run with $merging merged into $Story gave no test results" }
                default { "$Story could not take $merging" }
            }
            Stop-Claim $what $refusal.Details
        }
    }

    $storyTip = Get-BranchTip $repoPath $Story
    Invoke-WorktreeChange $repoPath {
        $null = Invoke-Git $repoPath @('worktree', 'prune')
        if (Test-Path -LiteralPath (Join-Path $directory '.git')) { return }
        if (Get-BranchTip $repoPath $Branch) { $null = Invoke-Git $repoPath @('worktree', 'add', $directory, $Branch) }
        else {
            $from = if ($storyTip) { $storyTip } else { $baseTip }
            $null = Invoke-Git $repoPath @('worktree', 'add', '-b', $Branch, $directory, $from)
        }
    }

    if ((Invoke-GitResult $directory @('rev-parse', '--verify', '--quiet', 'MERGE_HEAD')).Exit -eq 0) { exit 0 }

    $record = Read-RefusalRecord $repoPath $Branch
    $status = Invoke-GitResult $directory @('status', '--porcelain', '-z', '--untracked-files=all')
    if ($status.Exit -ne 0) { throw "git status failed (exit $($status.Exit)): $($status.Err.Trim())" }
    if ($status.Out) {
        if ($record -and -not (Test-Ancestor $directory $record.baseTip 'HEAD')) {
            # An entry is "XY path"; the old path of a rename follows as an entry of its own.
            $files = @($status.Out -split "`0" | Where-Object { $_ } | ForEach-Object { $_ -replace '^[ MADRCUT?!]{2} ', '' })
            Stop-Claim 'commit the uncommitted files, then claim again; the worktree lacks the code the merge failed against' $files
        }
        exit 0
    }

    if ($storyTip) { Merge-IntoWorktree $directory $storyTip $Story }
    if ($other -or ($record -and -not $storyTip)) { Merge-IntoWorktree $directory $baseTip $Base }
}
catch {
    [Console]::Error.WriteLine((Limit-Text "claim refused: $($_.Exception.Message)" $reasonBytes))
    exit 1
}
exit 0
