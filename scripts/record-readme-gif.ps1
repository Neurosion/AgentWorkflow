# Records docs/images/readme-walkthrough.gif: one frame per state of the readme workflow, each a headless-browser screenshot of the
# workflow viewer opened on that state by deep link. Builds the site locally (scripts/build-workflow-pages.ps1, into artifacts/readme-gif/),
# serves it on 127.0.0.1, checks each frame shows the rendered diagram, encodes a looping GIF with ffmpeg and moves it into place.
# The GIF is written under a temp name first, so any failure leaves the committed GIF unchanged. Setup: docs/dev-setup.md, section "README walkthrough GIF".
[CmdletBinding()]
param(
  # Edge or Chrome executable. Empty: first found of known Windows install paths, then msedge, chrome, microsoft-edge, google-chrome, chromium on PATH.
  [string] $Browser,
  # Command that runs aw, passed to build-workflow-pages.ps1 (e.g. dotnet,<path>/AgentWorkflow.Cli.dll). Empty: that script's default.
  [string[]] $Aw
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$work = Join-Path $repoRoot 'artifacts/readme-gif'
$site = Join-Path $work 'site'
$pages = Join-Path $work 'pages'
$profileDir = Join-Path $work 'profile'
$frames = Join-Path $work 'frames'
$tempGif = Join-Path $work 'readme-walkthrough.tmp.gif'
$target = Join-Path $repoRoot 'docs/images/readme-walkthrough.gif'
$targetDisplay = 'docs/images/readme-walkthrough.gif'
$exportPath = 'workflows/readme.json'
$viewport = '1280,800'
$secondsPerState = 2.5
$maxGifBytes = 5000000
$minFrameBytes = 20000
$budgetMs = 8000
$childWaitMs = 30000
$serverWaitSeconds = 30
$started = [Collections.Generic.List[Diagnostics.Process]]::new()

function Fail([string] $message) { throw [InvalidOperationException]::new("record-readme-gif: $message") }

function Fail-Missing([string] $tool) {
  Fail "$tool not found. Install it; see docs/dev-setup.md, section README walkthrough GIF."
}

function Find-OnPath([string[]] $names) {
  foreach ($name in $names) {
    # The WindowsApps python.exe and python3.exe are Store stubs that open the Store instead of running Python.
    $command = Get-Command $name -CommandType Application -ErrorAction SilentlyContinue |
      Where-Object { $_.Source -notmatch '[\\/]WindowsApps[\\/]' } | Select-Object -First 1
    if ($command) { return $command.Source }
  }
  $null
}

function Find-Browser {
  if ($Browser) {
    if (-not (Test-Path -LiteralPath $Browser -PathType Leaf)) { Fail-Missing "browser $Browser" }
    return [IO.Path]::GetFullPath($Browser)
  }
  $roots = @($env:ProgramFiles, ${env:ProgramFiles(x86)}, $env:LOCALAPPDATA) | Where-Object { $_ }
  $known = foreach ($root in $roots) {
    Join-Path $root 'Microsoft/Edge/Application/msedge.exe'
    Join-Path $root 'Google/Chrome/Application/chrome.exe'
  }
  $hit = $known | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
  if ($hit) { return $hit }
  $onPath = Find-OnPath @('msedge', 'chrome', 'microsoft-edge', 'google-chrome', 'chromium')
  if (-not $onPath) { Fail-Missing 'browser (Edge or Chrome)' }
  $onPath
}

# Starts a child with an argument list (no shell, no command string). Output is drained into the returned Out/Err tasks.
function Start-Child([string] $File, [string[]] $Arguments) {
  $info = [Diagnostics.ProcessStartInfo]::new($File)
  foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
  $info.UseShellExecute = $false
  $info.CreateNoWindow = $true
  $info.RedirectStandardOutput = $true
  $info.RedirectStandardError = $true
  $process = [Diagnostics.Process]::Start($info)
  $started.Add($process)
  [pscustomobject]@{ Process = $process; Out = $process.StandardOutput.ReadToEndAsync(); Err = $process.StandardError.ReadToEndAsync() }
}

# Waits for the child; on timeout stops it and its tree by id.
function Wait-Child($Child, [string] $What, [string] $Failure) {
  if (-not $Child.Process.WaitForExit($childWaitMs)) {
    Stop-Tree $Child.Process
    if ($Failure) { Fail "$Failure ($What did not finish within $($childWaitMs / 1000) s)" }
    Fail "$What did not finish within $($childWaitMs / 1000) s"
  }
  $Child.Process.WaitForExit()
}

function Stop-Tree([Diagnostics.Process] $Process) {
  if ($Process.HasExited) { return }
  if ($IsWindows) { & taskkill /PID $Process.Id /T /F 2>&1 | Out-Null } else { $Process.Kill($true) }
}

function Get-FreePort {
  $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
  $listener.Start()
  $port = $listener.LocalEndpoint.Port
  $listener.Stop()
  $port
}

function Get-DeepLink([int] $Port, [string] $Type, [string] $State) {
  "http://127.0.0.1:$Port/viewer/index.html?url=../$exportPath&type=$([Uri]::EscapeDataString($Type))&state=$([Uri]::EscapeDataString($State))"
}

function Get-BrowserArguments([string] $Url) {
  @('--headless', '--disable-gpu', '--hide-scrollbars', '--no-first-run', '--no-default-browser-check',
    "--user-data-dir=$profileDir", "--window-size=$viewport", "--virtual-time-budget=$budgetMs", $Url)
}

# Rendered DOM must hold a laid-out State group (box with a width) for every state of the type, the requested one marked selected,
# and route paths with a non-empty d when the type has more than one state (edges exist only after layout).
function Test-Diagram([string] $Dom, [string[]] $AllStates, [string] $Selected) {
  $start = $Dom.IndexOf('id="diagram"', [StringComparison]::Ordinal)
  if ($start -lt 0) { return $false }
  $end = $Dom.IndexOf('</svg>', $start, [StringComparison]::Ordinal)
  $svg = if ($end -lt 0) { $Dom.Substring($start) } else { $Dom.Substring($start, $end - $start) }
  $tags = @([regex]::Matches($svg, '<g\b[^>]*>') | ForEach-Object { $_.Value })
  foreach ($state in $AllStates) {
    $label = 'aria-label="State ' + [Net.WebUtility]::HtmlEncode($state) + '"'
    $tag = $tags | Where-Object { $_.Contains($label) } | Select-Object -First 1
    if (-not $tag) { return $false }
    $groupStart = $svg.IndexOf($tag, [StringComparison]::Ordinal)
    $groupEnd = $svg.IndexOf('</g>', $groupStart, [StringComparison]::Ordinal)
    $group = if ($groupEnd -lt 0) { $svg.Substring($groupStart) } else { $svg.Substring($groupStart, $groupEnd - $groupStart) }
    if ($group -notmatch '<rect\b[^>]*\bwidth="[1-9][0-9.]*"') { return $false }
    if ($state -ceq $Selected -and $tag -notmatch 'class="[^"]*\bselected\b') { return $false }
  }
  if ($AllStates.Count -gt 1 -and $svg -notmatch '<path\b[^>]*class="route"[^>]*\bd="[^"]+"') { return $false }
  $true
}

$exit = 0
$server = $null
try {
  $python = Find-OnPath @('python', 'python3')
  if (-not $python) { Fail-Missing 'Python' }
  $ffmpeg = Find-OnPath @('ffmpeg')
  if (-not $ffmpeg) { Fail-Missing 'ffmpeg' }
  $browserPath = Find-Browser

  New-Item -ItemType Directory -Path $work -Force | Out-Null
  if (Test-Path $frames) { Remove-Item $frames -Recurse -Force }
  New-Item -ItemType Directory -Path $frames, $profileDir -Force | Out-Null
  if (Test-Path $tempGif) { Remove-Item $tempGif -Force }

  $pwsh = [Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
  $buildArguments = @('-NoProfile', '-File', (Join-Path $PSScriptRoot 'build-workflow-pages.ps1'), '-SiteOut', $site, '-PagesOut', $pages)
  if ($Aw) { $buildArguments += @('-Aw', ($Aw -join ',')) }
  & $pwsh @buildArguments
  if ($LASTEXITCODE -ne 0) { Fail "building the site failed (exit $LASTEXITCODE)" }

  $export = Get-Content -LiteralPath (Join-Path $site $exportPath) -Raw | ConvertFrom-Json
  $steps = @(foreach ($type in $export.types) { foreach ($state in $type.states) { [pscustomobject]@{ Type = $type.name; State = $state.name } } })
  if ($steps.Count -eq 0) { Fail "no states in $exportPath" }
  foreach ($type in $export.types) { Write-Host "record-readme-gif: $($type.name): $(@($type.states | ForEach-Object { $_.name }) -join ', ')" }

  $port = Get-FreePort
  $server = Start-Child $python @('-m', 'http.server', "$port", '--bind', '127.0.0.1', '--directory', $site)
  Write-Host "record-readme-gif: server pid $($server.Process.Id) on 127.0.0.1:$port"
  $probe = "http://127.0.0.1:$port/$exportPath"
  $deadline = [DateTime]::UtcNow.AddSeconds($serverWaitSeconds)
  $ready = $false
  $http = [Net.Http.HttpClient]::new()
  $http.Timeout = [TimeSpan]::FromSeconds(2)
  try {
    while (-not $ready -and [DateTime]::UtcNow -lt $deadline) {
      if ($server.Process.HasExited) { Fail "server on 127.0.0.1:$port exited: $($server.Err.GetAwaiter().GetResult().Trim())" }
      try { $ready = $http.GetAsync($probe).GetAwaiter().GetResult().IsSuccessStatusCode } catch { Start-Sleep -Milliseconds 200 }
    }
  }
  finally { $http.Dispose() }
  if (-not $ready) { Fail "server on 127.0.0.1:$port did not answer within $serverWaitSeconds s" }

  $index = 0
  $paths = [Collections.Generic.List[string]]::new()
  $hashes = @{}
  foreach ($step in $steps) {
    $index++
    $label = "$($step.Type)/$($step.State)"
    $url = Get-DeepLink $port $step.Type $step.State
    $allStates = @($export.types | Where-Object { $_.name -eq $step.Type } | ForEach-Object { $_.states } | ForEach-Object { $_.name })

    $dump = Start-Child $browserPath (@('--dump-dom') + (Get-BrowserArguments $url))
    Wait-Child $dump "browser dump of $label" "diagram not rendered for $label"
    $dom = $dump.Out.GetAwaiter().GetResult()
    if ($dump.Process.ExitCode -ne 0 -or -not (Test-Diagram $dom $allStates $step.State)) { Fail "diagram not rendered for $label" }

    $png = Join-Path $frames ('{0:00}-{1}.png' -f $index, ($step.State -replace '[^A-Za-z0-9_.-]', '_'))
    $shot = Start-Child $browserPath ((Get-BrowserArguments $url) + @("--screenshot=$png"))
    Wait-Child $shot "browser screenshot of $label" "diagram not rendered for $label"
    if (-not (Test-Path -LiteralPath $png) -or (Get-Item -LiteralPath $png).Length -le $minFrameBytes) { Fail "diagram not rendered for $label (frame missing or not over $minFrameBytes bytes)" }

    $hash = (Get-FileHash -LiteralPath $png -Algorithm SHA256).Hash
    if ($hashes.ContainsKey($hash)) { Fail "frames $($hashes[$hash]) and $label are identical" }
    $hashes[$hash] = $label
    $paths.Add($png)
  }

  $culture = [Globalization.CultureInfo]::InvariantCulture
  $list = [Collections.Generic.List[string]]::new()
  foreach ($path in $paths) {
    $list.Add("file '$($path.Replace('\', '/').Replace("'", "'\''"))'")
    $list.Add('duration ' + $secondsPerState.ToString($culture))
  }
  $listPath = Join-Path $work 'frames.txt'
  [IO.File]::WriteAllText($listPath, ($list -join "`n") + "`n", [Text.UTF8Encoding]::new($false))

  $filter = 'fps=4,split[a][b];[a]palettegen=stats_mode=diff[p];[b][p]paletteuse=diff_mode=rectangle'
  $encode = Start-Child $ffmpeg @('-hide_banner', '-loglevel', 'error', '-y', '-f', 'concat', '-safe', '0', '-i', $listPath, '-filter_complex', $filter, '-loop', '0', '-f', 'gif', $tempGif)
  Wait-Child $encode 'ffmpeg'
  if ($encode.Process.ExitCode -ne 0) { Fail "ffmpeg failed (exit $($encode.Process.ExitCode)): $($encode.Err.GetAwaiter().GetResult().Trim())" }

  $size = (Get-Item -LiteralPath $tempGif).Length
  if ($size -ge $maxGifBytes) { Fail "GIF is $size bytes, limit is $maxGifBytes (kept at $tempGif)" }

  New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
  Move-Item -LiteralPath $tempGif -Destination $target -Force
  Write-Host "record-readme-gif: wrote $targetDisplay ($size bytes, $($steps.Count) states)"
}
catch {
  [Console]::Error.WriteLine($_.Exception.Message)
  $exit = 1
}
finally {
  foreach ($process in $started) {
    try { if (-not $process.HasExited) { Stop-Tree $process } } catch { }
  }
}
exit $exit
