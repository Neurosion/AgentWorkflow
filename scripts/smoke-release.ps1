<#
.SYNOPSIS
Proves one downloaded release asset runs: unpacks it, then
  aw asset (agentworkflow-cli-*)     `aw --version` prints exactly the expected version, exit 0
  server asset (agentworkflow-mcp-*) the server starts over stdio and answers tools/list with a non-empty list
Run once per asset by hand; recorded in AGENTWF-US-051.evidence. Same checks as smoke-release.sh. Exit 0 = pass.

.PARAMETER Asset
Path to the .zip or .tar.gz asset.

.PARAMETER ExpectedVersion
For example v1.2.3 (leading v optional). Default: the version in the asset file name.

.PARAMETER Workflow
Definition the server serves. Default samples/default.workflow.yaml beside this script.
#>
#Requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Asset,
    [string]$ExpectedVersion,
    [string]$Workflow
)

$ErrorActionPreference = 'Stop'

function Stop-Smoke([string]$Message) {
    [Console]::Error.WriteLine("smoke: FAIL: $Message")
    exit 1
}

if (-not (Test-Path -LiteralPath $Asset -PathType Leaf)) { Stop-Smoke "asset not found: $Asset" }
$file = Split-Path -Leaf $Asset

if ($file -like 'agentworkflow-cli-*') { $kind = 'aw'; $exe = 'AgentWorkflow.Cli' }
elseif ($file -like 'agentworkflow-mcp-*') { $kind = 'server'; $exe = 'AgentWorkflow.Mcp' }
else { Stop-Smoke "not an aw or server asset name: $file" }

if (-not $ExpectedVersion -and $file -match '^agentworkflow-[a-z]+-(v[0-9][^-]*)-') { $ExpectedVersion = $Matches[1] }
$version = "$ExpectedVersion".TrimStart('v')
if (-not $version) { Stop-Smoke "no version given and none in the asset name: $file" }

$work = Join-Path ([IO.Path]::GetTempPath()) ('aw-smoke-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    if ($file -like '*.zip') { Expand-Archive -LiteralPath $Asset -DestinationPath $work }
    elseif ($file -like '*.tar.gz') { tar -xzf $Asset -C $work; if ($LASTEXITCODE -ne 0) { Stop-Smoke "cannot unpack $file" } }
    else { Stop-Smoke "unknown archive kind: $file" }

    $path = Join-Path $work "$exe.exe"
    if (-not (Test-Path -LiteralPath $path)) { $path = Join-Path $work $exe }
    if (-not (Test-Path -LiteralPath $path)) { Stop-Smoke "$exe not found in $file" }

    if ($kind -eq 'aw') {
        $out = (& $path --version 2>&1 | Out-String).Trim()
        if ($LASTEXITCODE -ne 0) { Stop-Smoke "$exe --version exited $LASTEXITCODE`: $out" }
        if ($out -cne $version) { Stop-Smoke "aw --version printed '$out', expected $version" }
        Write-Host "smoke: ok: aw $out"
        exit 0
    }

    if (-not $Workflow) { $Workflow = Join-Path $PSScriptRoot '../samples/default.workflow.yaml' }
    if (-not (Test-Path -LiteralPath $Workflow)) { Stop-Smoke "workflow not found: $Workflow" }
    $publicKey = Join-Path $work 'public.pem'
    $ecdsa = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve]::CreateFromFriendlyName('nistP256'))
    try { Set-Content -LiteralPath $publicKey -Value $ecdsa.ExportSubjectPublicKeyInfoPem() } finally { $ecdsa.Dispose() }
    $store = Join-Path $work 'store'
    New-Item -ItemType Directory -Path $store | Out-Null

    $info = [Diagnostics.ProcessStartInfo]::new($path)
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.Environment['Store__Kind'] = 'file'
    $info.Environment['Store__File__Root'] = $store
    $info.Environment['Workflows__default__Path'] = (Resolve-Path -LiteralPath $Workflow).Path
    $info.Environment['Session__PublicKeyPath'] = $publicKey
    $process = [Diagnostics.Process]::Start($info)
    $errors = $process.StandardError.ReadToEndAsync()
    $process.StandardInput.WriteLine('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"smoke","version":"0"}}}')
    $process.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
    $process.StandardInput.WriteLine('{"jsonrpc":"2.0","id":2,"method":"tools/list"}')
    $process.StandardInput.Flush()
    $responses = ''
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    $reader = $process.StandardOutput
    $pending = $reader.ReadLineAsync()
    while ([DateTime]::UtcNow -lt $deadline -and $responses -notmatch '"id":2') {
        if ($pending.Wait(500)) {
            if ($null -eq $pending.Result) { break }
            $responses += $pending.Result + "`n"
            $pending = $reader.ReadLineAsync()
        }
    }
    $process.StandardInput.Close()
    if (-not $process.WaitForExit(10000)) { $process.Kill() }

    if ($responses -notmatch '"id":2') {
        $said = (($errors.Result -split "`n") | Where-Object { $_ -notmatch '^(info:|      )' }) -join ' '
        Stop-Smoke "no tools/list answer. Server said: $($said.Substring(0, [Math]::Min(400, $said.Length)))"
    }
    if ($responses -notmatch '"tools":\[\{') { Stop-Smoke 'tools/list answered with an empty tool list' }
    # The server reports its assembly version: the release version plus ".0".
    $reported = '"serverInfo":\{[^}]*"version":"' + [regex]::Escape($version) + '(\.0)?"'
    if ($responses -cnotmatch $reported) { Stop-Smoke "server did not report version $version in initialize" }
    Write-Host "smoke: ok: server $version answered tools/list"
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
