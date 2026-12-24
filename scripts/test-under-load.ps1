# Repeats the session-cleanup check under CPU and disk load (the load of a busy CI runner) and reports how many runs pass.
# Starts one CPU-busy process per logical core plus one process that writes to disk the whole time, builds the test project once,
# then runs the two session-cleanup tests -Runs times in a row. Only the processes this script starts are stopped, by id, in `finally`
# (normal end, failure and Ctrl+C). The run log goes to .scratch/test-under-load.log; each failing run keeps its test output there.
# Exit code 0 when every run passed, 1 otherwise. Setup: docs/dev-setup.md, section "Test under load".
[CmdletBinding()]
param(
  # Number of runs; at least 1.
  [int] $Runs = 50,
  # Burner process count. 0: logical core count.
  [int] $Burners = 0,
  [string] $Configuration = 'Release',
  # Test methods to repeat (xUnit method names).
  [string[]] $Methods = @(
    'The_session_files_are_deleted_once_the_server_has_initialised_not_only_at_the_end',
    'An_acp_agent_that_holds_the_config_briefly_still_ends_with_no_session_files'
  )
)

$ErrorActionPreference = 'Stop'
if ($Runs -lt 1) {
  [Console]::Error.WriteLine("-Runs must be 1 or more (got $Runs); no load started.")
  exit 2
}

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$scratch = Join-Path $repoRoot '.scratch'
New-Item -ItemType Directory -Force -Path $scratch | Out-Null
$log = Join-Path $scratch 'test-under-load.log'
$writerFile = Join-Path $scratch 'load-writer.bin'
$project = Join-Path $repoRoot 'tests/AgentWorkflow.Tests/AgentWorkflow.Tests.csproj'
$count = if ($Burners -gt 0) { $Burners } else { [Environment]::ProcessorCount }
$pwsh = (Get-Process -Id $PID).Path
$started = [Collections.Generic.List[int]]::new()

function Write-Log([string] $Line) {
  Add-Content -Path $log -Value $Line
  Write-Host $Line
}

function Start-Load([string] $Command) {
  $p = Start-Process -FilePath $pwsh -ArgumentList @('-NoProfile', '-NonInteractive', '-Command', $Command) -WindowStyle Hidden -PassThru
  $started.Add($p.Id)
  $p.Id
}

Set-Content -Path $log -Value "test-under-load $(Get-Date -Format o) runs=$Runs burners=$count os=$([Runtime.InteropServices.RuntimeInformation]::OSDescription) config=$Configuration"
$passed = 0
$failed = [Collections.Generic.List[int]]::new()
try {
  Push-Location $repoRoot
  try {
    & dotnet build $project -c $Configuration --nologo -v q 2>&1 | Out-File -FilePath (Join-Path $scratch 'test-under-load.build.log')
    if ($LASTEXITCODE -ne 0) { throw "build failed; see .scratch/test-under-load.build.log" }
  } finally { Pop-Location }

  $burnerIds = 1..$count | ForEach-Object { Start-Load 'while ($true) { [Math]::Sqrt(12345.678) | Out-Null }' }
  $writerCmd = "`$b = New-Object byte[] 4MB; while (`$true) { [IO.File]::WriteAllBytes('$($writerFile -replace "'", "''")', `$b) }"
  $writerId = Start-Load $writerCmd
  Write-Log "load started: burners=$($burnerIds -join ',') writer=$writerId"

  $exe = Get-ChildItem -Path (Join-Path $repoRoot "tests/AgentWorkflow.Tests/bin/$Configuration") -Recurse -Filter 'AgentWorkflow.Tests.exe' | Select-Object -First 1
  $filter = $Methods | ForEach-Object { '-method'; "*.$_" }
  for ($i = 1; $i -le $Runs; $i++) {
    if ($exe) { $out = & $exe.FullName @filter 2>&1 | Out-String }
    else { $out = & dotnet test --project $project -c $Configuration --no-build -- @filter 2>&1 | Out-String }
    # A filter that matches nothing exits 0 too; require every method to have run.
    if ($LASTEXITCODE -eq 0 -and $out -match "Total: $($Methods.Count),") {
      $passed++
      Write-Log "run $i/${Runs}: pass"
    } else {
      $failed.Add($i)
      Write-Log "run $i/${Runs}: FAIL (exit $LASTEXITCODE)"
      Add-Content -Path $log -Value $out
    }
  }
} finally {
  foreach ($id in $started) {
    Stop-Process -Id $id -Force -ErrorAction SilentlyContinue
  }
  $left = @($started | Where-Object { Get-Process -Id $_ -ErrorAction SilentlyContinue })
  Remove-Item -Path $writerFile -Force -ErrorAction SilentlyContinue
  Write-Log "load stopped: started=$($started.Count) still-alive=$($left.Count)"
}

Write-Log "result: $passed/$Runs passed, failing runs: $(if ($failed.Count) { $failed -join ',' } else { 'none' })"
if ($failed.Count -gt 0) { exit 1 }
exit 0
