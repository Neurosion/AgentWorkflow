#!/usr/bin/env pwsh
# Claim-submit loop and failure exit codes through the real `aw` tool verbs, from PowerShell 7.
# AW: the aw command, e.g. "dotnet src/AgentWorkflow.Cli/bin/Release/net10.0/AgentWorkflow.Cli.dll" (split on spaces; no spaces in paths).
# Everything lives in a temp dir that is removed at the end. The credential goes to a file in that dir and is never printed.
# Inline JSON as an argument relies on PowerShell 7.3+ ($PSNativeCommandArgumentPassing = Windows); Windows PowerShell 5.1 is not supported here.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $env:AW) { throw "set AW to the aw command, e.g. AW='dotnet path/to/AgentWorkflow.Cli.dll'" }
$awParts = @($env:AW -split '\s+' | Where-Object { $_ })
$awExe = $awParts[0]
$awPre = @($awParts | Select-Object -Skip 1)

$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$workflow = if ($env:WORKFLOW) { $env:WORKFLOW } else { Join-Path $repo 'samples/getting-started.workflow.yaml' }

# Native output is decoded and piped input encoded as UTF-8 whatever the console code page.
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$OutputEncoding = [Text.UTF8Encoding]::new($false)

$tmp = Join-Path ([IO.Path]::GetTempPath()) ("aw-loop-" + [Guid]::NewGuid().ToString('N'))
$proj = Join-Path $tmp 'proj'; $keys = Join-Path $tmp 'keys'; $work = Join-Path $tmp 'work'; $shim = Join-Path $tmp 'shim'
New-Item -ItemType Directory -Force $proj, $keys, $work, $shim | Out-Null

function Fail([string]$message) { throw "FAIL: $message" }

# Invoke-Aw <name> <stdin or $null> <args...>: stdout in $work/<name>.out, stderr in $work/<name>.err; returns the exit code.
function Invoke-Aw([string]$name, $stdin, [string[]]$awArgs) {
    $out = Join-Path $work "$name.out"; $err = Join-Path $work "$name.err"
    if ($null -ne $stdin) { $stdin | & $awExe @awPre @awArgs 1> $out 2> $err }
    else { & $awExe @awPre @awArgs 1> $out 2> $err }
    return $LASTEXITCODE
}
function Read-Out([string]$name) { return (Get-Content -Raw -Encoding utf8 (Join-Path $work "$name.out")) }
function Read-Err([string]$name) { return (Get-Content -Raw -Encoding utf8 (Join-Path $work "$name.err")) }
function Read-Json([string]$name) { return (Read-Out $name | ConvertFrom-Json) }

function Assert-Ok([string]$name, $stdin, [string[]]$awArgs) {
    $code = Invoke-Aw $name $stdin $awArgs
    if ($code -ne 0) { [Console]::Error.WriteLine((Read-Err $name)); Fail "${name}: exit $code, want 0" }
    # ConvertFrom-Json accepts empty input; JsonDocument rejects it.
    try { [Text.Json.JsonDocument]::Parse([string](Read-Out $name)).Dispose() } catch { Fail "${name}: stdout is not one JSON document" }
}
function Assert-Code([int]$want, [string]$name, [string[]]$awArgs) {
    $code = Invoke-Aw $name $null $awArgs
    if ($code -ne $want) { [Console]::Error.WriteLine((Read-Err $name)); Fail "${name}: exit $code, want $want" }
    if ((Get-Item (Join-Path $work "$name.out")).Length -ne 0) { Fail "${name}: stdout not empty on exit $code" }
    if ((Get-Item (Join-Path $work "$name.err")).Length -eq 0) { Fail "${name}: stderr empty on exit $code" }
}

try {
    $passphrase = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(24)) -replace '[/+=]', ''
    $env:AW_SIGNING_PASSPHRASE = $passphrase
    $env:Session__Passphrase__From = 'env'

    # setup refuses unless an `aw` command is on PATH (it wires hooks by name); the shim only has to exist.
    Set-Content -Path (Join-Path $shim 'aw.cmd') -Value '@echo off'
    $savedPath = $env:PATH
    $env:PATH = $shim + [IO.Path]::PathSeparator + $env:PATH
    $setupCode = Invoke-Aw 'setup' $null @('setup', '--dir', $proj, '--client', 'generic', '--store', 'file', '--workflow', $workflow, '--keys-dir', $keys)
    $env:PATH = $savedPath
    if ($setupCode -ne 0) { [Console]::Error.WriteLine((Read-Err 'setup')); Fail "setup failed ($setupCode)" }

    $base = Join-Path $proj '.agentworkflow/local.env'
    $cred = Join-Path $work 'dev.env'
    $mintCode = Invoke-Aw 'mint' $null @('mint', 'dev', '--actor', 'dev-1', '--format', 'env', '--env-file', $base)
    if ($mintCode -ne 0) { [Console]::Error.WriteLine((Read-Err 'mint')); Fail "mint failed ($mintCode)" }
    Move-Item -Force (Join-Path $work 'mint.out') $cred
    if (-not (Select-String -Path $cred -Pattern '^Identity__Credential=' -Quiet)) { Fail 'mint wrote no Identity__Credential line' }
    $envs = @('--env-file', $base, '--env-file', $cred)

    # Non-ASCII built from code points so the script's own encoding does not matter.
    $eacute = [char]0xE9; $ouml = [char]0xF6; $dash = [char]0x2014; $check = [char]0x2713
    $text = "He said `"h${eacute}llo w${ouml}rld`" $dash $check`nline two"
    $inline = @"
{"title":"inline","description":"He said \"h${eacute}llo w${ouml}rld\" $dash $check\nline two"}
"@

    # AC6: list, get, claim, submit via @out.json. AC9: inline JSON with quotes, spaces, non-ASCII and \n reads back equal.
    Assert-Ok 'create-a' $null (@('create', 'task', '--output', $inline) + $envs)
    $a = (Read-Json 'create-a').id
    Assert-Ok 'list' $null (@('list') + $envs)
    Assert-Ok 'get-a' $null (@('get', $a) + $envs)
    Assert-Ok 'claim-a' $null (@('claim', $a) + $envs)
    $claimA = Read-Json 'claim-a'
    if ($claimA.state -ne 'in-progress') { Fail 'claim: item not in-progress' }
    if (-not ($claimA.context.parts.description -ceq $text)) { Fail 'inline JSON did not read back equal (PS7 inline JSON unsupported: docs name @file or @-)' }
    Set-Content -Path (Join-Path $work 'out.json') -Value '{}' -Encoding utf8NoBOM
    Assert-Ok 'submit-a' $null (@('submit', $a, '--output', "@$(Join-Path $work 'out.json')", '--trigger', 'ready-for-review') + $envs)
    Assert-Ok 'get-a2' $null (@('get', $a) + $envs)
    if ((Read-Json 'get-a2').state -ne 'in-review') { Fail 'submit @out.json: item not in-review' }

    # AC8: JSON on stdin through @-, for create and submit; non-ASCII survives because $OutputEncoding is UTF-8 without BOM.
    Assert-Ok 'create-b' $inline (@('create', 'task', '--output', '@-') + $envs)
    $b = (Read-Json 'create-b').id
    Assert-Ok 'claim-b' $null (@('claim', $b) + $envs)
    if (-not ((Read-Json 'claim-b').context.parts.description -ceq $text)) { Fail 'stdin JSON did not read back equal' }
    Assert-Ok 'submit-b' '{}' (@('submit', $b, '--output', '@-', '--trigger', 'ready-for-review') + $envs)
    if ((Read-Json 'submit-b').state -ne 'in-review') { Fail 'submit via @-: item not in-review' }

    # AC10: failure codes, empty stdout, a message on stderr.
    Assert-Code 1 'refusal' (@('submit', $a, '--output', '{}', '--trigger', 'approve') + $envs)
    Assert-Code 2 'unknown-verb' @('nosuchverb')
    Assert-Code 2 'no-credential' @('list', '--env-file', $base)

    Assert-Ok 'create-c' $null (@('create', 'task', '--output', '{"title":"busy"}') + $envs)
    $c = (Read-Json 'create-c').id
    $leases = Join-Path $proj '.agentworkflow/items/.leases'
    New-Item -ItemType Directory -Force $leases | Out-Null
    # Holding the item's lease lock makes claim wait out the store's 30 s lock timeout, then fail store-busy.
    $holder = [IO.File]::Open((Join-Path $leases "$c.lock"), 'OpenOrCreate', 'ReadWrite', 'None')
    try { Assert-Code 3 'store-busy' (@('claim', $c) + $envs) } finally { $holder.Dispose() }

    # Credential never reaches captured output.
    $token = ((Get-Content -Raw $cred).Trim() -replace '^Identity__Credential=', '')
    $leaked = Get-ChildItem $work -File | Where-Object { $_.Name -ne 'dev.env' } | Select-String -SimpleMatch $token -List
    if ($leaked) { Fail 'credential leaked into output' }

    Write-Host 'loop.ps1 ok'
}
finally {
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}
# The last native call is an expected failure; CI's pwsh wrapper exits with $LASTEXITCODE.
exit 0
