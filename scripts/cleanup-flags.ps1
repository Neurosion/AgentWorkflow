<#
.SYNOPSIS
  Flag entries for the cleanup scripts' -EmitFlags output. Dot-source it.
.DESCRIPTION
  New-CleanupFlag builds one report-issue flag entry; Write-CleanupFlags writes {"items":[...]} to stdout, or nothing when empty.
#>

function New-CleanupFlag([string]$Copy, [string]$Reason, [string]$Rule, [string]$Detail) {
    $description = "Cleanup kept ${Copy}: $Reason."
    if ($Detail) { $description += " $Detail" }
    [ordered]@{
        type        = 'flag'
        title       = "Cleanup kept ${Copy}: $Reason"
        category    = 'cleanup-skipped'
        description = $description
        signature   = "cleanup-skipped|system|$Rule"
    }
}

function Write-CleanupFlags([object[]]$Entries) {
    $list = @($Entries | Where-Object { $_ })
    if ($list.Count -eq 0) { return }
    $json = [ordered]@{ items = $list } | ConvertTo-Json -Depth 6 -Compress
    [Console]::Out.Write($json)
    [Console]::Out.Flush()
}
