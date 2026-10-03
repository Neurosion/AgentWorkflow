<#
.SYNOPSIS
  Mints role tokens against the local feed, taking the signing secret and host settings from the repo's .mcp.json.
.DESCRIPTION
  The secret is loaded into this process only and never printed. Output: JSON of role -> token.
#>
[CmdletBinding()]
param(
    [string[]]$Roles = @('dev'),
    [string]$Actor = 'local',
    [string]$Workflow = 'default',
    [string]$Server = 'workflow-dev',
    [string]$Feed = $(if ($env:AW_LOCAL_FEED) { $env:AW_LOCAL_FEED } else { Join-Path $HOME '.nuget-local' })
)

$ErrorActionPreference = 'Stop'
$config = Get-Content (Join-Path $PSScriptRoot '..\.mcp.json') -Raw | ConvertFrom-Json
foreach ($p in $config.mcpServers.$Server.env.PSObject.Properties) {
    Set-Item -Path "Env:$($p.Name)" -Value $p.Value
}

dotnet dnx AgentWorkflow.Mcp --prerelease --add-source $Feed --yes -- mint-token --workflow $Workflow --roles ($Roles -join ',') --actor $Actor
exit $LASTEXITCODE
