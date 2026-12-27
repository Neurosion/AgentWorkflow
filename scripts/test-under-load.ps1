# Repeats a test check under CPU and disk load (the load of a busy CI runner) and reports how many runs pass.
# Starts one CPU-busy process per logical core plus one process that writes to disk the whole time, builds the target once,
# then runs the selected tests -Runs times in a row: the two session-cleanup tests by default, named methods with -Methods,
# or every test of the target with -All. Only the processes this script starts are stopped, by id, in `finally`
# (normal end, failure and Ctrl+C). The run log goes to .scratch/test-under-load.log; each failing run keeps its test output there.
# Exit code 0 when every run passed, 1 otherwise, 2 for bad input (no load started). Setup: docs/dev-setup.md, section "Test under load".
[CmdletBinding()]
param(
  # Number of runs; at least 1.
  [int] $Runs = 50,
  # Burner process count. 0: logical core count.
  [int] $Burners = 0,
  [string] $Configuration = 'Release',
  # Test project (.csproj) or solution (.slnx) to build and run, relative to the repo root.
  [string] $Target = 'tests/AgentWorkflow.Tests/AgentWorkflow.Tests.csproj',
  # Run every test of -Target; -Methods is ignored.
  [switch] $All,
  # Test methods to repeat (xUnit method names). Needs a .csproj -Target.
  [string[]] $Methods = @(
    'The_session_files_are_deleted_once_the_server_has_initialised_not_only_at_the_end',
    'An_acp_agent_that_holds_the_config_briefly_still_ends_with_no_session_files'
  )
)

$ErrorActionPreference = 'Stop'

function Stop-BadInput([string] $Message) {
  [Console]::Error.WriteLine("$Message; no load started.")
  exit 2
}

if ($Runs -lt 1) { Stop-BadInput "-Runs must be 1 or more (got $Runs)" }

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if ([IO.Path]::IsPathRooted($Target)) { Stop-BadInput "-Target must be relative to the repo root (got '$Target')" }
if ($Target -notmatch '\.(csproj|slnx)$') { Stop-BadInput "-Target must end in .csproj or .slnx (got '$Target')" }
$project = [IO.Path]::GetFullPath((Join-Path $repoRoot $Target))
if (-not $project.StartsWith($repoRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
  Stop-BadInput "-Target is outside the repo (got '$Target')"
}
if (-not (Test-Path -LiteralPath $project -PathType Leaf)) { Stop-BadInput "-Target does not exist (got '$Target')" }
$isSolution = $project.EndsWith('.slnx', [StringComparison]::OrdinalIgnoreCase)
if ($isSolution -and -not $All) { Stop-BadInput "-Target '$Target' is a solution; add -All (-Methods filters one project)" }

$scratch = Join-Path $repoRoot '.scratch'
New-Item -ItemType Directory -Force -Path $scratch | Out-Null
$log = Join-Path $scratch 'test-under-load.log'
$writerFile = Join-Path $scratch 'load-writer.bin'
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

$scope = if ($All) { 'all tests' } else { "methods=$($Methods -join ',')" }
Set-Content -Path $log -Value "test-under-load $(Get-Date -Format o) runs=$Runs burners=$count os=$([Runtime.InteropServices.RuntimeInformation]::OSDescription) config=$Configuration target=$Target $scope"
if ($All -and $PSBoundParameters.ContainsKey('Methods')) { Write-Log '-All given: -Methods ignored' }
$passed = 0
$failed = [Collections.Generic.List[int]]::new()
try {
  Push-Location $repoRoot
  try {
    & dotnet build $project -c $Configuration --nologo -v q 2>&1 | Out-File -FilePath (Join-Path $scratch 'test-under-load.build.log')
    if ($LASTEXITCODE -ne 0) { throw "build failed; see .scratch/test-under-load.build.log" }
  } finally { Pop-Location }

  $exe = $null
  if (-not $isSolution) {
    $name = [IO.Path]::GetFileNameWithoutExtension($project)
    $exe = Get-ChildItem -Path (Join-Path ([IO.Path]::GetDirectoryName($project)) "bin/$Configuration") -Recurse -Filter "$name.exe" | Select-Object -First 1
  }

  # One test run; $RunFilter is the xUnit filter arguments (empty: every test). The test exe prints "Total: n,";
  # `dotnet test` prints "total: n" for the solution or project.
  function Invoke-Tests([string[]] $RunFilter) {
    if ($isSolution) { $o = & dotnet test --solution $project -c $Configuration --no-build 2>&1 | Out-String }
    elseif ($exe) { $o = & $exe.FullName @RunFilter 2>&1 | Out-String }
    else { $o = & dotnet test --project $project -c $Configuration --no-build -- @RunFilter 2>&1 | Out-String }
    $t = @([regex]::Matches($o, '(?i)\btotal: (\d+)') | ForEach-Object { [int] $_.Groups[1].Value })
    [pscustomobject]@{ Exit = $LASTEXITCODE; Output = $o; Totals = $t }
  }

  # Each method runs alone before any load starts: a name that matches no test (a filter matching nothing exits 0 too)
  # is refused. The sum is the exact total every loaded run must report; a theory counts once per case.
  $expectedTotal = 0
  if (-not $All) {
    foreach ($m in $Methods) {
      $probe = Invoke-Tests @('-method', "*.$m")
      $n = if ($probe.Exit -eq 0 -and $probe.Totals.Count -eq 1) { $probe.Totals[0] } else { 0 }
      if ($n -lt 1) { Stop-BadInput "-Methods '$m' matches no passing test in '$Target'" }
      $expectedTotal += $n
    }
  }
  $filter = if ($All) { @() } else { $Methods | ForEach-Object { '-method'; "*.$_" } }

  $burnerIds = 1..$count | ForEach-Object { Start-Load 'while ($true) { [Math]::Sqrt(12345.678) | Out-Null }' }
  $writerCmd = "`$b = New-Object byte[] 4MB; while (`$true) { [IO.File]::WriteAllBytes('$($writerFile -replace "'", "''")', `$b) }"
  $writerId = Start-Load $writerCmd
  Write-Log "load started: burners=$($burnerIds -join ',') writer=$writerId"

  for ($i = 1; $i -le $Runs; $i++) {
    $r = Invoke-Tests $filter
    $out = $r.Output
    $exit = $r.Exit
    # -All: no total is zero (a solution prints one aggregate total; a project with no tests fails the exit code).
    $ran = if ($All) { $r.Totals.Count -ge 1 -and @($r.Totals | Where-Object { $_ -lt 1 }).Count -eq 0 } else { $r.Totals -contains $expectedTotal }
    if ($exit -eq 0 -and $ran) {
      $passed++
      Write-Log "run $i/${Runs}: pass"
    } else {
      $failed.Add($i)
      Write-Log "run $i/${Runs}: FAIL (exit $exit)"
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
