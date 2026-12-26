<#
.SYNOPSIS
  Fast-forwards Branch (main) on Remote to a commit whose CI passed. Never moves Branch backwards or sideways.
.DESCRIPTION
  Fetches Branch and all tags from Remote, then compares Branch's tip with Sha:
    - equal: pushes nothing; publish=true only when no `v*` tag points at Sha (a re-run after a release that failed before tagging).
    - Branch is an ancestor of Sha: pushes `Sha:refs/heads/<Branch>` without any force option, then promoted=true publish=true.
    - Sha is an ancestor of Branch: refuses as a stale run, nothing pushed.
    - otherwise: refuses, Branch moved independently, nothing pushed.
  A refused push echoes git's output, then names the cause (branch protection, missing Workflows: write, rejected token, or a race).
  The token is never a parameter: the push uses the credential actions/checkout stored from PROMOTE_TOKEN.
  Prints `promoted=<bool> publish=<bool>` and, when GITHUB_OUTPUT is set, appends both as step outputs.
  Exit 0 on success; exit 1 on every refusal, with Branch unchanged.
.EXAMPLE
  pwsh ./scripts/promote-main.ps1 -Sha $env:GITHUB_SHA
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][AllowEmptyString()][string]$Sha,
    [string]$Remote = 'origin',
    [string]$Branch = 'main',
    [string]$Repo = (Get-Location).Path
)

function Fail([string]$message) { [Console]::Error.WriteLine($message); exit 1 }

# A value starting with '-' would be read by git as an option.
foreach ($pair in @(@('-Sha', $Sha), @('-Remote', $Remote), @('-Branch', $Branch), @('-Repo', $Repo))) {
    if ($pair[1] -and $pair[1].StartsWith('-')) { Fail "$($pair[0]) value '$($pair[1])' must not start with '-'" }
}
if ($Sha -notmatch '^[0-9a-f]{40}$') { Fail "-Sha '$Sha' must be 40 lowercase hex characters" }

$env:GIT_TERMINAL_PROMPT = '0'

function Stop-WithError([string]$message) { Write-Output "::error::$message"; exit 1 }

function Write-Result([bool]$promoted, [bool]$publish) {
    $line = "promoted=$($promoted.ToString().ToLowerInvariant()) publish=$($publish.ToString().ToLowerInvariant())"
    if ($env:GITHUB_OUTPUT) {
        $text = "promoted=$($promoted.ToString().ToLowerInvariant())`npublish=$($publish.ToString().ToLowerInvariant())`n"
        [System.IO.File]::AppendAllText($env:GITHUB_OUTPUT, $text)
    }
    Write-Output $line
    exit 0
}

# The remote's own text can name the repository ("AgentWorkflow"); classification must not see it.
function Get-PushCause([string]$stderr, [string]$remoteUrl) {
    $text = $stderr
    foreach ($needle in @($remoteUrl, $Remote)) { if ($needle) { $text = $text.Replace($needle, '') } }
    if ($text -match 'protected branch|status check') { return 'branch protection (docs/releasing.md#main-protection)' }
    if ($text -cmatch 'workflow') { return 'PROMOTE_TOKEN lacks Workflows: write (docs/releasing.md#promote-token)' }
    if ($text -match 'Authentication failed|\b403\b|Invalid username or token') { return 'PROMOTE_TOKEN rejected (docs/releasing.md#promote-token)' }
    return 'main moved during promote; re-run'
}

git -C $Repo cat-file -e "$Sha^{commit}" 2>$null
if ($LASTEXITCODE -ne 0) { Fail "-Sha '$Sha' is not a commit in '$Repo'" }

git -C $Repo fetch --quiet --tags $Remote "refs/heads/$Branch" 2>&1 | ForEach-Object { [Console]::Error.WriteLine($_) }
if ($LASTEXITCODE -ne 0) { Fail "git fetch of '$Branch' from '$Remote' failed; nothing promoted" }
$mainSha = (git -C $Repo rev-parse --verify --quiet 'FETCH_HEAD^{commit}')
if ($LASTEXITCODE -ne 0 -or -not $mainSha) { Fail "'$Branch' on '$Remote' is not a commit" }

$shortSha = $Sha.Substring(0, 7)
$shortMain = (git -C $Repo rev-parse --short $mainSha)

if ($mainSha -eq $Sha) {
    $tags = @(git -C $Repo tag --points-at $Sha --list 'v*')
    Write-Result $false ($tags.Count -eq 0)
}

git -C $Repo merge-base --is-ancestor $Sha $mainSha
if ($LASTEXITCODE -eq 0) {
    Stop-WithError "stale run: $Branch $shortMain already contains $shortSha; nothing promoted, $Branch unchanged."
}

git -C $Repo merge-base --is-ancestor $mainSha $Sha
if ($LASTEXITCODE -ne 0) {
    Stop-WithError "main moved independently: $Branch $shortMain is not an ancestor of $shortSha. Re-sync staging from main (docs/releasing.md#re-sync-staging)."
}

$remoteUrl = (git -C $Repo remote get-url $Remote 2>$null)
$pushOutput = (git -C $Repo push $Remote "${Sha}:refs/heads/$Branch" 2>&1 | ForEach-Object { "$_" }) -join "`n"
if ($LASTEXITCODE -ne 0) {
    [Console]::Error.WriteLine($pushOutput)
    $cause = Get-PushCause $pushOutput $remoteUrl
    Stop-WithError "push to $Branch refused: $cause; $Branch unchanged."
}

Write-Result $true $true
