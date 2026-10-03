<#
.SYNOPSIS
  Packs AgentWorkflow.Mcp as a dotnet tool into a local NuGet folder feed.
.DESCRIPTION
  Each run stamps a unique prerelease version, so a running server (which locks its own package version)
  never blocks the next pack. Consumers run: dotnet dnx AgentWorkflow.Mcp --prerelease --add-source <feed> --yes
#>
[CmdletBinding()]
param(
    [string]$Feed = $(if ($env:AW_LOCAL_FEED) { $env:AW_LOCAL_FEED } else { Join-Path $HOME '.nuget-local' }),
    [string]$BaseVersion = '0.1.0',
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\src\AgentWorkflow.Mcp\AgentWorkflow.Mcp.csproj'
$version = "$BaseVersion-local.$([DateTime]::UtcNow.ToString('yyyyMMddHHmmss'))"
New-Item -ItemType Directory -Force $Feed | Out-Null

# Build into a private artifacts folder so the pack never touches bin/ that a running server has locked.
$work = Join-Path ([IO.Path]::GetTempPath()) 'aw-pack'
dotnet pack $project -c $Configuration -o $Feed --artifacts-path $work "-p:PackageVersion=$version" -p:DisableGitVersionTask=true --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Packed AgentWorkflow.Mcp $version to $Feed"
