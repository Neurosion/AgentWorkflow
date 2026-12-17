<#
.SYNOPSIS
  Records a repo's branches and worktree registrations, then compares them later to show a test run left them alone.
.DESCRIPTION
  Record writes `git for-each-ref refs/heads` (name and sha) and `git worktree list --porcelain` to -State.
  Compare re-reads both and exits 1 printing added, removed and changed lines when they differ from -State; exit 0 when equal.
  A missing -State file exits 2. The repo is always given explicitly.
.EXAMPLE
  ./scripts/check-checkout-untouched.ps1 -Repo . -State .scratch/checkout.state -Mode Record
  dotnet test
  ./scripts/check-checkout-untouched.ps1 -Repo . -State .scratch/checkout.state -Mode Compare
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repo,
    [Parameter(Mandatory)][string]$State,
    [Parameter(Mandatory)][ValidateSet('Record', 'Compare')][string]$Mode
)

$ErrorActionPreference = 'Stop'

function Get-Snapshot([string]$repoPath) {
    $refs = @(git -C $repoPath for-each-ref '--format=%(refname) %(objectname)' refs/heads)
    if ($LASTEXITCODE -ne 0) { throw "git for-each-ref failed in '$repoPath'" }
    $trees = @(git -C $repoPath worktree list --porcelain | Where-Object { $_ -ne "" })
    if ($LASTEXITCODE -ne 0) { throw "git worktree list failed in '$repoPath'" }
    $lines = @('[refs/heads]') + $refs + @('[worktrees]') + $trees
    return $lines
}

function Get-RefName([string]$line) { return ($line -split ' ', 2)[0] }
function Test-RefLine([string]$line) { return $line -like 'refs/heads/* *' }

$statePath = [IO.Path]::GetFullPath($State, (Get-Location).Path)
$current = Get-Snapshot $Repo

if ($Mode -eq 'Record') {
    $parent = Split-Path -Parent $statePath
    if (-not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Path $parent | Out-Null }
    [IO.File]::WriteAllText($statePath, (($current -join "`n") + "`n"))
    exit 0
}

if (-not (Test-Path -LiteralPath $statePath)) { [Console]::Error.WriteLine("state file not found: $State"); exit 2 }
$recorded = @(([IO.File]::ReadAllText($statePath) -split "`n") | Where-Object { $_ -ne '' })

$removed = @($recorded | Where-Object { $current -notcontains $_ })
$added = @($current | Where-Object { $recorded -notcontains $_ })
if ($removed.Count -eq 0 -and $added.Count -eq 0) { exit 0 }

# A ref on both sides with a different sha is one changed line, not an add plus a remove.
$changed = @()
foreach ($r in @($removed | Where-Object { Test-RefLine $_ })) {
    $name = Get-RefName $r
    $match = $added | Where-Object { (Test-RefLine $_) -and (Get-RefName $_) -eq $name } | Select-Object -First 1
    if (-not $match) { continue }
    $changed += "changed: $name $(($r -split ' ')[1]) -> $(($match -split ' ')[1])"
    $removed = @($removed | Where-Object { $_ -ne $r })
    $added = @($added | Where-Object { $_ -ne $match })
}
foreach ($l in $changed) { Write-Output $l }
foreach ($l in $removed) { Write-Output "removed: $l" }
foreach ($l in $added) { Write-Output "added: $l" }
[Console]::Error.WriteLine("checkout changed: branches or worktree registrations differ from the recorded state")
exit 1
