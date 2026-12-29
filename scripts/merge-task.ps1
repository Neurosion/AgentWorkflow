<#
.SYNOPSIS
  Merges a task branch into its story branch when the merge is clean and the full suite passes.
.DESCRIPTION
  Success prints {"merge-commit":"<40 hex>"}. A refusal prints nothing and is recorded for merge-refusal.ps1. Both exit 0.
  No verdict (lock not obtained, git failed): exit 1 with the cause on stderr and nothing on stdout.
.PARAMETER Retry
  Finishes an interrupted merge; a recorded refusal whose tips are unchanged stands and nothing is merged.
.EXAMPLE
  ./scripts/merge-task.ps1 -Repo . -Task task/S-1.a -Story agents/worktrees/S-1 -Base main -WorktreeRoot agents/worktrees
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repo,
    [Parameter(Mandatory)][string]$Task,
    [Parameter(Mandatory)][string]$Story,
    [Parameter(Mandatory)][string]$Base,
    [Parameter(Mandatory)][string]$WorktreeRoot,
    [switch]$Retry,
    [int]$LockWaitSeconds,
    [int]$SuiteLimitSeconds,
    [string]$SuiteCommand
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

try {
    $limits = @{}
    foreach ($name in 'LockWaitSeconds', 'SuiteLimitSeconds', 'SuiteCommand') {
        if ($PSBoundParameters.ContainsKey($name)) { $limits[$name] = $PSBoundParameters[$name] }
    }
    . (Join-Path $PSScriptRoot 'story-merge.ps1')
    $merge = Invoke-StoryMerge -Repo $Repo -Story $Story -Base $Base -Branches $Task -WorktreeRoot $WorktreeRoot -RecordFor $Task -Retry:$Retry @limits
    if ($merge.Commit) {
        [Console]::Out.Write((@{ 'merge-commit' = $merge.Commit } | ConvertTo-Json -Compress))
    }
}
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
exit 0
