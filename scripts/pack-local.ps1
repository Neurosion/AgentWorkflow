<#
.SYNOPSIS
  Packs AgentWorkflow.Cli (the aw command) and AgentWorkflow.Mcp (the server it starts) as dotnet tools into a local NuGet folder feed.
.DESCRIPTION
  Each run stamps a unique prerelease version, so a running server (which locks its own package version)
  never blocks the next pack. Consumers install the aw command with: dotnet tool install --global AgentWorkflow.Cli --prerelease --add-source <feed>;
  a machine that already has an older local build updates it with: dotnet tool update --global AgentWorkflow.Cli --prerelease --add-source <feed>;
  aw run and the agent launches from aw setup start the server through dnx too, so point them at the feed with Run:Server:Command/Args or a NuGet.config entry for the feed (the tool verbs run in process and need neither).
#>
[CmdletBinding()]
param(
    [string]$Feed = $(if ($env:AW_LOCAL_FEED) { $env:AW_LOCAL_FEED } else { Join-Path $HOME '.nuget-local' }),
    # Default: GitVersion's next version, so local packs sort above every released version.
    [string]$BaseVersion,
    [string]$Configuration = 'Release',
    # Newest local versions kept in the feed and the package cache.
    [int]$Keep = 2
)

$ErrorActionPreference = 'Stop'
$projects = 'Cli', 'Mcp' | ForEach-Object { Join-Path $PSScriptRoot "..\src\AgentWorkflow.$_\AgentWorkflow.$_.csproj" }
$project = $projects[0]
if (-not $BaseVersion) {
    $BaseVersion = dotnet msbuild $project -restore -t:GetVersion -getProperty:GitVersion_MajorMinorPatch -nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
$version = "$BaseVersion-local.$([DateTime]::UtcNow.ToString('yyyyMMddHHmmss'))"
New-Item -ItemType Directory -Force $Feed | Out-Null

# Build into a private artifacts folder so the pack never touches bin/ that a running server has locked.
$work = Join-Path ([IO.Path]::GetTempPath()) 'aw-pack'
foreach ($p in $projects) {
    dotnet pack $p -c $Configuration -o $Feed --artifacts-path $work "-p:PackageVersion=$version" -p:DisableGitVersionTask=true --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "Packed AgentWorkflow.Cli and AgentWorkflow.Mcp $version to $Feed"

# Every pack adds one package per runtime (about 30 MB each); drop all but the newest $Keep local versions, in the feed and in the
# global package cache. A version a running server has locked is skipped and goes on the next pack.
$stamp = 'local\.(\d+)'
$stale = Get-ChildItem $Feed -File -Filter 'AgentWorkflow.*' |
    Where-Object { $_.Name -match '^AgentWorkflow\.(Cli|Mcp)' -and $_.Name -match "$stamp\.s?nupkg$" } |
    Group-Object { [regex]::Match($_.Name, $stamp).Groups[1].Value } |
    Sort-Object Name -Descending | Select-Object -Skip $Keep
foreach ($group in $stale) {
    $group.Group | Remove-Item -Force -ErrorAction SilentlyContinue
    $cache = Join-Path $HOME '.nuget\packages'
    foreach ($id in 'agentworkflow.cli*', 'agentworkflow.mcp*') {
        Get-ChildItem $cache -Directory -Filter $id -ErrorAction SilentlyContinue | ForEach-Object {
            Get-ChildItem $_.FullName -Directory -Filter "*-local.$($group.Name)" |
                Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}
if ($stale) { Write-Host "Pruned $(@($stale).Count) older local version(s); kept newest $Keep." }
