<#
.SYNOPSIS
  Prints the review finding for the refusal recorded by a task's last merge, else nothing.
.DESCRIPTION
  Output: {"outcome":"findings","findings":[{"title","text"}]}. File and test names come from task code and are data only.
.EXAMPLE
  ./scripts/merge-refusal.ps1 -Repo . -Task task/S-1.a
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repo,
    [Parameter(Mandatory)][string]$Task
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$shown = 20

try {
    . (Join-Path $PSScriptRoot 'story-merge.ps1')
    Assert-BranchName $Task '-Task'
    $record = Read-RefusalRecord $Repo $Task
    if (-not $record) { exit 0 }

    $details = @($record.details)
    $list = ($details | Select-Object -First $shown) -join "`n"
    if ($details.Count -gt $shown) { $list += "`nand $($details.Count - $shown) more" }
    $what = switch ($record.kind) {
        'conflict' { "Merging $($record.branch) into the story branch conflicts in:" }
        'tests-failed' { "The test suite fails once $($record.branch) is merged into the story branch. Failed tests:" }
        'no-test-results' { "The test run on the merge of $($record.branch) gave no test results:" }
        default { "The story branch could not be moved to take $($record.branch):" }
    }
    $finding = [ordered]@{ title = "Merge refused: $($record.kind)"; text = "$what`n$list" }
    [Console]::Out.Write(([ordered]@{ outcome = 'findings'; findings = @($finding) } | ConvertTo-Json -Depth 4 -Compress))
}
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
exit 0
