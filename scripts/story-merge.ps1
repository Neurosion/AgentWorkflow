<#
.SYNOPSIS
  Merges task branches into a story branch when the merge is clean and the full suite passes on the result. Dot-source it.
.DESCRIPTION
  Invoke-StoryMerge works in a detached throwaway worktree <WorktreeRoot>/mg-<story id> under an exclusive lock per story, and moves the story branch with
  a compare-and-swap only after the suite passed. Main, the remote and every other ref are never written. It returns {Commit, Refusal}: a Refusal
  {Kind, Branch, Details} of kind conflict, tests-failed, no-test-results or branch-unavailable, or else the commit. It throws when it can give no verdict
  on the code (lock not obtained, git failed); nothing is recorded then.
#>

# The suite of the `run-tests` catalog command (samples/commands.yaml): arguments, fixed environment values and output rules. Its `max-output` limit is
# counted on stdout: the suite that writes past it is stopped and gives no test results.
$SuiteArguments = @('test', '-p:VSTestCLIRunSettings=RunConfiguration.TreatNoTestsAsError=true')
$SuiteEnvironment = [ordered]@{
    DOTNET_NOLOGO                 = '1'
    MSBUILDDISABLENODEREUSE       = '1'
    DOTNET_CLI_USE_MSBUILD_SERVER = '0'
    UseSharedCompilation          = 'false'
    TESTINGPLATFORM_EXITCODE_IGNORE = '8'
    DOTNET_CLI_UI_LANGUAGE        = 'en'
}
$SuiteExpectOutput = '(?i)\btotal(?: tests)?:\s*[1-9]'
$SuiteRejectOutput = '(?m)Discovered:\s+\S+ \(0 test cases[^\r\n]*|\S+\.dll \([^)]*\) Zero tests ran'
$SuiteReportLines = '(?im)^\s*failed\s+\S.*$'
$SuiteLimitSeconds = 45 * 60
$LockWaitSeconds = 50 * 60
$SuiteOutputLimit = 8388608

$Utf8 = [System.Text.UTF8Encoding]::new($false)

function Format-Limit([int]$Seconds) {
    $result = if ($Seconds % 60 -eq 0) { "$($Seconds / 60)m" } else { "${Seconds}s" }
    return $result
}

# Runs a program to its end, to the time limit, or until it writes more than MaxBytes to stdout (the whole process tree is then killed). Both streams are
# read to their end and at most MaxBytes of each are kept; output is read as UTF-8.
function Invoke-Captured([string]$Program, [string[]]$Arguments, [string]$Directory, [System.Collections.IDictionary]$Environment, [int]$TimeoutSeconds = 0,
    [long]$MaxBytes = [long]::MaxValue) {
    $info = [System.Diagnostics.ProcessStartInfo]::new($Program)
    foreach ($a in $Arguments) { $info.ArgumentList.Add($a) }
    if ($Directory) { $info.WorkingDirectory = $Directory }
    if ($Environment) { foreach ($key in $Environment.Keys) { $info.Environment[$key] = $Environment[$key] } }
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $process = [System.Diagnostics.Process]::Start($info)
    # Index 0 is stdout, 1 is stderr.
    $streams = @($process.StandardOutput.BaseStream, $process.StandardError.BaseStream)
    $kept = @([System.IO.MemoryStream]::new(), [System.IO.MemoryStream]::new())
    $buffers = @([byte[]]::new(65536), [byte[]]::new(65536))
    $reads = @($streams[0].ReadAsync($buffers[0], 0, 65536), $streams[1].ReadAsync($buffers[1], 0, 65536))
    $live = [System.Collections.Generic.List[int]]@(0, 1)
    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    $drain = $null
    $timedOut = $false
    $tooMuch = $false
    while ($true) {
        if ($process.HasExited) {
            if ($live.Count -eq 0) { break }
            # A process left behind can hold the pipes open; what arrived so far is enough.
            if (-not $drain) { $drain = [System.Diagnostics.Stopwatch]::StartNew() }
            elseif ($drain.Elapsed.TotalSeconds -ge 30) { break }
        }
        elseif ($TimeoutSeconds -gt 0 -and -not $timedOut -and $clock.Elapsed.TotalSeconds -ge $TimeoutSeconds) {
            $timedOut = $true
            $process.Kill($true)
        }
        if ($live.Count -eq 0) {
            $null = $process.WaitForExit(100)
            continue
        }
        $ready = [System.Threading.Tasks.Task]::WaitAny([System.Threading.Tasks.Task[]]@(foreach ($i in $live) { $reads[$i] }), 100)
        if ($ready -lt 0) { continue }
        $at = $live[$ready]
        $count = if ($reads[$at].IsCompletedSuccessfully) { $reads[$at].Result } else { 0 }
        if ($count -eq 0) {
            $live.RemoveAt($ready)
            continue
        }
        $room = $MaxBytes - $kept[$at].Length
        $kept[$at].Write($buffers[$at], 0, [int][System.Math]::Min([long]$count, $room))
        if ($at -eq 0 -and $count -gt $room -and -not $tooMuch) {
            $tooMuch = $true
            $process.Kill($true)
        }
        $reads[$at] = $streams[$at].ReadAsync($buffers[$at], 0, 65536)
    }
    $result = [pscustomobject]@{
        Exit     = $process.ExitCode
        Out      = $Utf8.GetString($kept[0].ToArray())
        Err      = $Utf8.GetString($kept[1].ToArray())
        TimedOut = $timedOut
        TooMuch  = $tooMuch
    }
    return $result
}

function Invoke-GitResult([string]$Directory, [string[]]$Arguments) {
    $result = Invoke-Captured 'git' (@('-C', $Directory, '-c', 'core.quotepath=off') + $Arguments) '' @{ GIT_TERMINAL_PROMPT = '0' }
    return $result
}

# Git output of a call that must succeed.
function Invoke-Git([string]$Directory, [string[]]$Arguments) {
    $run = Invoke-GitResult $Directory $Arguments
    if ($run.Exit -ne 0) { throw "git $($Arguments -join ' ') failed (exit $($run.Exit)): $($run.Err.Trim())" }
    $result = $run.Out.Trim()
    return $result
}

# The commit at a local branch, or $null when there is no such branch.
function Get-BranchTip([string]$Repo, [string]$Branch) {
    $run = Invoke-GitResult $Repo @('rev-parse', '--verify', '--quiet', "refs/heads/$Branch^{commit}")
    if ($run.Exit -eq 1) { return $null }
    if ($run.Exit -ne 0) { throw "git rev-parse of branch $Branch failed (exit $($run.Exit)): $($run.Err.Trim())" }
    $result = $run.Out.Trim()
    return $result
}

function Test-Ancestor([string]$Repo, [string]$Ancestor, [string]$Commit) {
    $run = Invoke-GitResult $Repo @('merge-base', '--is-ancestor', $Ancestor, $Commit)
    if ($run.Exit -gt 1) { throw "git merge-base failed (exit $($run.Exit)): $($run.Err.Trim())" }
    return $run.Exit -eq 0
}

function Assert-BranchName([string]$Name, [string]$Parameter) {
    if ($Name -notmatch '^[A-Za-z0-9][A-Za-z0-9/_.-]*$' -or $Name.Contains('..')) { throw "refused $Parameter '$Name': not a branch name" }
}

# task/S-1.a -> S-1.a, agents/worktrees/S-1 -> S-1
function Get-ItemId([string]$Branch) {
    $id = $Branch -replace '^(task|agents/worktrees)/', ''
    if ($id -notmatch '^[A-Za-z0-9][A-Za-z0-9_.-]*$') { throw "refused branch '$Branch': no item id" }
    return $id
}

function Get-StoryMergeFolder([string]$Repo) {
    $common = Invoke-Git $Repo @('rev-parse', '--path-format=absolute', '--git-common-dir')
    $result = Join-Path $common 'aw-story-merge'
    return $result
}

function Get-RefusalRecordPath([string]$Repo, [string]$Task) {
    $result = Join-Path (Get-StoryMergeFolder $Repo) "$(Get-ItemId $Task).json"
    return $result
}

# The refusal recorded for a task by its last merge: {taskTip, baseTip, kind, branch, details}, or $null.
function Read-RefusalRecord([string]$Repo, [string]$Task) {
    $path = Get-RefusalRecordPath $Repo $Task
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { return $null }
    $result = Get-Content -LiteralPath $path -Raw -Encoding utf8 | ConvertFrom-Json
    return $result
}

function Remove-RefusalRecord([string]$Repo, [string]$Task) {
    $path = Get-RefusalRecordPath $Repo $Task
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
}

# An exclusive lock on a file; the operating system releases it when the process ends.
function Lock-File([string]$Path, [int]$WaitSeconds, [string]$Refusal) {
    $null = New-Item -ItemType Directory -Force -Path (Split-Path $Path)
    $deadline = [DateTime]::UtcNow.AddSeconds($WaitSeconds)
    $announced = $false
    while ($true) {
        try { return [System.IO.File]::Open($Path, 'OpenOrCreate', 'ReadWrite', 'None') }
        catch [System.IO.IOException] {
            if ([DateTime]::UtcNow -ge $deadline) { throw $Refusal }
            if (-not $announced) { [Console]::Error.WriteLine("waiting for $Path"); $announced = $true }
            Start-Sleep -Milliseconds 200
        }
    }
}

# git's worktree bookkeeping fails when two stories add or remove a worktree at once.
function Invoke-WorktreeChange([string]$Repo, [scriptblock]$Change) {
    $lock = Lock-File (Join-Path (Get-StoryMergeFolder $Repo) '.worktrees.lock') 120 'worktree lock not obtained in 2m'
    try { & $Change }
    finally { $lock.Dispose() }
}

# Removes the throwaway worktree, registered or left over. Only ever called with <WorktreeRoot>/mg-<story id>.
function Remove-Throwaway([string]$Repo, [string]$Path) {
    Invoke-WorktreeChange $Repo {
        if (Test-Path -LiteralPath $Path) {
            $null = Invoke-GitResult $Repo @('worktree', 'remove', '--force', $Path)
            if (Test-Path -LiteralPath $Path) { Remove-Item -LiteralPath $Path -Recurse -Force }
        }
        $null = Invoke-Git $Repo @('worktree', 'prune')
    }
}

# The worktree that has the branch checked out, or $null.
function Get-CheckoutOf([string]$Repo, [string]$Branch) {
    $path = $null
    foreach ($line in (Invoke-Git $Repo @('worktree', 'list', '--porcelain')) -split "`n") {
        if ($line.StartsWith('worktree ')) { $path = $line.Substring(9).Trim() }
        elseif ($line.Trim() -ceq "branch refs/heads/$Branch") { return $path }
    }
    return $null
}

# The merge commit on the story branch that first brought the task tip in; the story tip when no merge did.
function Get-BringingCommit([string]$Repo, [string]$StoryTip, [string]$TaskTip) {
    $lines = (Invoke-Git $Repo @('rev-list', '--first-parent', '--reverse', '--merges', $StoryTip, "^$TaskTip")) -split "`n"
    foreach ($commit in $lines | Where-Object { $_ }) {
        $commit = $commit.Trim()
        if ((Test-Ancestor $Repo $TaskTip $commit) -and -not (Test-Ancestor $Repo $TaskTip "$commit^1")) { return $commit }
    }
    return $StoryTip
}

# The suite's verdict on a checkout: $null on a pass, else {Kind, Details}.
function Test-Suite([string]$Directory, [string]$Command, [int]$LimitSeconds) {
    $noResults = { param([string[]]$Why) [pscustomobject]@{ Kind = 'no-test-results'; Details = $Why } }
    $run = Invoke-Captured $Command $SuiteArguments $Directory $SuiteEnvironment $LimitSeconds $SuiteOutputLimit
    if (-not $run.TooMuch -and $run.TimedOut) { return & $noResults "time limit of $(Format-Limit $LimitSeconds) reached" }
    $output = $run.Out -replace '\x1b\[[0-9;]*m', ''
    $failed = @([regex]::Matches($output, $SuiteReportLines) | ForEach-Object {
            $_.Value.Trim() -replace '(?i)^failed\s+', '' -replace '\s*(\([^()]*s\)|\[[^\]]*s\])$', ''
        } | Select-Object -Unique)
    if ($run.TooMuch) { return & $noResults (@("the suite wrote more than $SuiteOutputLimit bytes to stdout") + $failed) }
    $rejected = @([regex]::Matches($output, $SuiteRejectOutput) | ForEach-Object { $_.Value.Trim() })
    if ($rejected.Count -gt 0) { return & $noResults (@('tests were not found: a test project lost test discovery') + $rejected) }
    $counted = $output -match $SuiteExpectOutput
    if ($run.Exit -eq 0 -and $counted) { return $null }
    if ($run.Exit -ne 0 -and $counted -and $failed.Count -gt 0) { return [pscustomobject]@{ Kind = 'tests-failed'; Details = $failed } }
    $tail = @(($output + "`n" + $run.Err) -split "`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ } | Select-Object -Last 5)
    return & $noResults (@("exit code $($run.Exit) without a test result") + $tail)
}

# Merges the pending branches, at the commits in Tips, into the throwaway worktree, runs the suite and moves the story branch. Returns {Commit, Refusal}.
function Merge-InThrowaway {
    param([string]$Repo, [string]$Story, [string[]]$Pending, [hashtable]$Tips, [string]$OldTip, [string]$Directory, [string]$SuiteCommand, [int]$SuiteLimit)
    $refusal = { param($Kind, $Branch, [string[]]$Details) [pscustomobject]@{ Commit = $null; Refusal = [pscustomobject]@{ Kind = $Kind; Branch = $Branch; Details = $Details } } }
    foreach ($branch in $Pending) {
        # Without rerere: a remembered resolution must not merge a conflict nobody reviewed.
        $merge = Invoke-GitResult $Directory @('-c', 'rerere.enabled=false', 'merge', '--no-ff', '-m', "merge($(Get-ItemId $branch)): task joins its story branch", $Tips[$branch])
        if ($merge.Exit -eq 0) { continue }
        $unmerged = @((Invoke-Git $Directory @('diff', '--name-only', '--diff-filter=U', '-z')) -split "`0" | Where-Object { $_ })
        if ($unmerged.Count -eq 0) { throw "git merge of $branch failed (exit $($merge.Exit)): $($merge.Err.Trim()) $($merge.Out.Trim())" }
        return & $refusal 'conflict' $branch $unmerged
    }

    $merged = Invoke-Git $Directory @('rev-parse', 'HEAD')
    $verdict = Test-Suite $Directory $SuiteCommand $SuiteLimit
    if ($verdict) { return & $refusal $verdict.Kind ($Pending -join ', ') $verdict.Details }

    $checkout = Get-CheckoutOf $Repo $Story
    if ($checkout) { return & $refusal 'branch-unavailable' ($Pending -join ', ') "the story branch $Story is checked out in $checkout" }
    $expected = if ($OldTip) { $OldTip } else { '0' * 40 }
    $update = Invoke-GitResult $Repo @('update-ref', "refs/heads/$Story", $merged, $expected)
    if ($update.Exit -ne 0) {
        if ((Get-BranchTip $Repo $Story) -eq $OldTip) { throw "git update-ref of $Story failed: $($update.Err.Trim())" }
        return & $refusal 'branch-unavailable' ($Pending -join ', ') "the story branch $Story changed during the merge"
    }
    return [pscustomobject]@{ Commit = $merged; Refusal = $null }
}

<#
.SYNOPSIS
  Merges Branches into the story branch Story, creating it from Base when missing.
.PARAMETER RecordFor
  One of Branches: the task branch whose refusal is recorded for merge-refusal.ps1; its older record is deleted first.
.PARAMETER Retry
  With RecordFor: a record whose task and base tips are unchanged is the result, and nothing is merged.
#>
function Invoke-StoryMerge {
    param(
        [Parameter(Mandatory)][string]$Repo,
        [Parameter(Mandatory)][string]$Story,
        [Parameter(Mandatory)][string]$Base,
        [Parameter(Mandatory)][string[]]$Branches,
        [Parameter(Mandatory)][string]$WorktreeRoot,
        [string]$RecordFor,
        [switch]$Retry,
        [int]$LockWaitSeconds = $script:LockWaitSeconds,
        [int]$SuiteLimitSeconds = $script:SuiteLimitSeconds,
        [string]$SuiteCommand = 'dotnet'
    )

    Assert-BranchName $Story '-Story'
    Assert-BranchName $Base '-Base'
    foreach ($b in $Branches) { Assert-BranchName $b '-Task' }
    if ($Story -eq $Base) { throw "refused -Story '$Story': it is the base branch" }
    $storyId = Get-ItemId $Story
    $repoPath = Invoke-Git $Repo @('rev-parse', '--show-toplevel')

    $result = { param($Commit, $Refusal) [pscustomobject]@{ Commit = $Commit; Refusal = $Refusal } }

    # The recorded refusal when it still applies; any other record is deleted.
    $recorded = {
        if (-not $RecordFor) { return }
        $record = if ($Retry) { Read-RefusalRecord $repoPath $RecordFor }
        if ($record) {
            $baseTip = Get-BranchTip $repoPath $Story
            if (-not $baseTip) { $baseTip = Get-BranchTip $repoPath $Base }
            if ($record.taskTip -eq (Get-BranchTip $repoPath $RecordFor) -and $record.baseTip -eq $baseTip) { return $record }
        }
        Remove-RefusalRecord $repoPath $RecordFor
    }
    $asResult = { param($Record) & $result $null ([pscustomobject]@{ Kind = $Record.kind; Branch = $Record.branch; Details = @($Record.details) }) }

    $record = & $recorded
    if ($record) { return & $asResult $record }

    $lockPath = Join-Path (Get-StoryMergeFolder $repoPath) "$storyId.lock"
    $lock = Lock-File $lockPath $LockWaitSeconds "story merge lock for $storyId not obtained in $(Format-Limit $LockWaitSeconds)"
    try {
        $record = & $recorded
        if ($record) { return & $asResult $record }

        $storyTip = Get-BranchTip $repoPath $Story
        $startTip = if ($storyTip) { $storyTip } else { Get-BranchTip $repoPath $Base }
        if (-not $startTip) { throw "there is no branch $Base to start $Story from" }
        $tips = @{}
        foreach ($b in $Branches) {
            $tips[$b] = Get-BranchTip $repoPath $b
            if (-not $tips[$b]) { throw "there is no branch $b to merge" }
        }

        $pending = @($Branches | Where-Object { -not $storyTip -or -not (Test-Ancestor $repoPath $tips[$_] $storyTip) })
        if ($pending.Count -eq 0) { return & $result (Get-BringingCommit $repoPath $storyTip $tips[$Branches[-1]]) $null }

        $directory = Join-Path ([System.IO.Path]::GetFullPath($WorktreeRoot, [System.IO.Path]::GetFullPath($repoPath))) "mg-$storyId"
        Remove-Throwaway $repoPath $directory
        try {
            Invoke-WorktreeChange $repoPath { $null = Invoke-Git $repoPath @('worktree', 'add', '--detach', $directory, $startTip) }
            $outcome = Merge-InThrowaway $repoPath $Story $pending $tips $storyTip $directory $SuiteCommand $SuiteLimitSeconds
            $refusal = $outcome.Refusal
            if ($refusal -and $RecordFor) {
                $path = Get-RefusalRecordPath $repoPath $RecordFor
                $json = [ordered]@{
                    taskTip = $tips[$RecordFor]; baseTip = $startTip
                    kind = $refusal.Kind; branch = $refusal.Branch; details = @($refusal.Details)
                } | ConvertTo-Json -Depth 4
                [System.IO.File]::WriteAllText("$path.tmp", $json, $Utf8)
                Move-Item -LiteralPath "$path.tmp" -Destination $path -Force
            }
            return $outcome
        }
        finally {
            # A file still open must not turn the verdict into a failure; the next merge removes the leftover.
            try { Remove-Throwaway $repoPath $directory }
            catch { [Console]::Error.WriteLine("left $directory behind: $($_.Exception.Message)") }
        }
    }
    finally { $lock.Dispose() }
}
