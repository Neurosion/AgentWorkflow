# Records docs/images/readme-walkthrough.gif: the readme workflow in the workflow viewer, one rest picture per state plus the in-between
# pictures of every step change (the viewer's state-change motion). Builds the site locally (scripts/build-workflow-pages.ps1, into artifacts/readme-gif/),
# serves it on 127.0.0.1 and drives ONE headless Edge/Chrome session over the DevTools protocol (pwsh ClientWebSocket): it clicks each state in turn
# and keeps the screencast frames (fallback: Page.captureScreenshot polling). Per step it checks that in-between pictures exist and that the rest shows
# its state; it checks the viewer's computed motion durations (0 < d < 0.5 s, 0 under reduced motion) and the size limit, then encodes a looping GIF
# with ffmpeg and moves it into place. The GIF is written under a temp name first, so any failure leaves the committed GIF unchanged.
# Dot-sourcing the file only defines the functions (used for a quick check of Get-TransitionProblem).
# Setup: docs/dev-setup.md, section "README walkthrough GIF".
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
$secondsPerState = 2.5
$maxGifBytes = 5000000
$childWaitMs = 30000
$serverWaitSeconds = 30
$minGapMs = 60          # frames closer together than this are thinned out (keeps the GIF small)
$minDelayMs = 40        # GIF delays under 20 ms play as 100 ms
$maxDelayMs = 400       # a long wait inside a step change is not part of the motion
$quietMs = 350          # no new picture for this long: the step has settled
$minStepMs = 600
$maxStepMs = 4000
$maxMotionSeconds = 0.5
$started = [Collections.Generic.List[Diagnostics.Process]]::new()
$clock = [Diagnostics.Stopwatch]::StartNew()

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

# $Hashes: picture hashes of one step change, first = the rest before, last = the rest after. $null when a run of at least 2 consecutive
# pictures that differ from each other and from both rests exists; otherwise the failure message. A repeated picture shows no progress.
function Get-TransitionProblem([string[]] $Hashes, [string] $Label) {
  $problem = "no in-between picture for $Label"
  if ($null -eq $Hashes -or $Hashes.Count -lt 4) { return $problem }
  $before = $Hashes[0]
  $after = $Hashes[$Hashes.Count - 1]
  $run = 0
  $previous = $null
  for ($i = 1; $i -lt $Hashes.Count - 1; $i++) {
    $hash = $Hashes[$i]
    if ($hash -eq $before -or $hash -eq $after) { $run = 0; $previous = $null; continue }
    if ($hash -eq $previous) { continue }
    $previous = $hash
    $run++
    if ($run -ge 2) { return $null }
  }
  $problem
}

# ---- DevTools protocol over one WebSocket. Frames the browser pushes are collected on the session as they arrive.

function Connect-Cdp([string] $WebSocketUrl) {
  $ws = [Net.WebSockets.ClientWebSocket]::new()
  $ws.ConnectAsync([Uri]::new($WebSocketUrl), [Threading.CancellationToken]::None).GetAwaiter().GetResult() | Out-Null
  [pscustomobject]@{
    Ws = $ws; Buffer = [byte[]]::new(1MB); Stream = [IO.MemoryStream]::new(); Pending = $null; Id = 0
    Mode = 'screencast'; Frames = [Collections.Generic.List[object]]::new(); Last = $null; LastArrivalMs = 0
  }
}

function Receive-Cdp($Session, [int] $TimeoutMs) {
  $deadline = $clock.ElapsedMilliseconds + $TimeoutMs
  while ($true) {
    if ($null -eq $Session.Pending) {
      $Session.Pending = $Session.Ws.ReceiveAsync([ArraySegment[byte]]::new($Session.Buffer), [Threading.CancellationToken]::None)
    }
    $left = [int][Math]::Max(0, $deadline - $clock.ElapsedMilliseconds)
    if (-not $Session.Pending.Wait($left)) { return $null }
    $result = $Session.Pending.Result
    $Session.Pending = $null
    if ($result.MessageType -eq [Net.WebSockets.WebSocketMessageType]::Close) { Fail 'the browser closed the debugging connection' }
    $Session.Stream.Write($Session.Buffer, 0, $result.Count)
    if ($result.EndOfMessage) {
      $text = [Text.Encoding]::UTF8.GetString($Session.Stream.ToArray())
      $Session.Stream.SetLength(0)
      return ($text | ConvertFrom-Json -Depth 30)
    }
  }
}

function Send-Cdp($Session, [string] $Method, [hashtable] $Params) {
  $Session.Id++
  $id = $Session.Id
  $message = [ordered]@{ id = $id; method = $Method }
  if ($Params) { $message.params = $Params }
  $bytes = [Text.Encoding]::UTF8.GetBytes(($message | ConvertTo-Json -Depth 10 -Compress))
  $Session.Ws.SendAsync([ArraySegment[byte]]::new($bytes), [Net.WebSockets.WebSocketMessageType]::Text, $true, [Threading.CancellationToken]::None).GetAwaiter().GetResult() | Out-Null
  $id
}

# A pushed screencast frame is stored with its arrival time and acknowledged (the browser sends no more until it is).
function Receive-Event($Session, $Message) {
  if ($Message.method -ne 'Page.screencastFrame') { return }
  $bytes = [Convert]::FromBase64String($Message.params.data)
  $hash = [BitConverter]::ToString([Security.Cryptography.SHA256]::HashData($bytes))
  $Session.Last = [pscustomobject]@{ At = $clock.ElapsedMilliseconds; Bytes = $bytes; Hash = $hash }
  $Session.Frames.Add($Session.Last)
  $Session.LastArrivalMs = $clock.ElapsedMilliseconds
  Send-Cdp $Session 'Page.screencastFrameAck' @{ sessionId = $Message.params.sessionId } | Out-Null
}

function Invoke-Cdp($Session, [string] $Method, [hashtable] $Params) {
  $id = Send-Cdp $Session $Method $Params
  $deadline = $clock.ElapsedMilliseconds + 20000
  while ($clock.ElapsedMilliseconds -lt $deadline) {
    $message = Receive-Cdp $Session 1000
    if ($null -eq $message) { continue }
    if ($message.PSObject.Properties['id'] -and $message.id -eq $id) {
      if ($message.PSObject.Properties['error']) { Fail "DevTools $Method failed: $($message.error.message)" }
      return $message.result
    }
    Receive-Event $Session $message
  }
  Fail "DevTools $Method did not answer within 20 s"
}

# Pumps incoming messages for $Ms (screencast mode) or polls screenshots for $Ms (fallback mode).
function Wait-Cdp($Session, [int] $Ms) {
  $until = $clock.ElapsedMilliseconds + $Ms
  while ($clock.ElapsedMilliseconds -lt $until) {
    if ($Session.Mode -eq 'screencast') {
      $message = Receive-Cdp $Session ([int][Math]::Min(50, [Math]::Max(1, $until - $clock.ElapsedMilliseconds)))
      if ($null -ne $message) { Receive-Event $Session $message }
    }
    else {
      $shot = Invoke-Cdp $Session 'Page.captureScreenshot' @{ format = 'png' }
      $bytes = [Convert]::FromBase64String($shot.data)
      $hash = [BitConverter]::ToString([Security.Cryptography.SHA256]::HashData($bytes))
      if ($null -eq $Session.Last -or $Session.Last.Hash -ne $hash) {
        $Session.Last = [pscustomobject]@{ At = $clock.ElapsedMilliseconds; Bytes = $bytes; Hash = $hash }
        $Session.Frames.Add($Session.Last)
        $Session.LastArrivalMs = $clock.ElapsedMilliseconds
      }
      Start-Sleep -Milliseconds 20
    }
  }
}

function Get-Value($Session, [string] $Expression) {
  $result = Invoke-Cdp $Session 'Runtime.evaluate' @{ expression = $Expression; returnByValue = $true; awaitPromise = $true }
  if ($result.PSObject.Properties['exceptionDetails']) { Fail "page script failed: $($result.exceptionDetails.exception.description)" }
  if ($result.result.PSObject.Properties['value']) { return $result.result.value }
  $null
}

function Test-Page($Session, [string] $Expression) { (Get-Value $Session $Expression) -eq $true }

function Click-Element($Session, [string] $Selector) {
  $json = $Selector | ConvertTo-Json -Compress
  $box = Get-Value $Session "(() => { const e = document.querySelector($json); if (!e) return null; const r = e.getBoundingClientRect(); return [r.left + r.width / 2, r.top + r.height / 2]; })()"
  if ($null -eq $box) { Fail "nothing to click for $Selector" }
  $x = [double]$box[0]; $y = [double]$box[1]
  Invoke-Cdp $Session 'Input.dispatchMouseEvent' @{ type = 'mouseMoved'; x = $x; y = $y } | Out-Null
  Invoke-Cdp $Session 'Input.dispatchMouseEvent' @{ type = 'mousePressed'; x = $x; y = $y; button = 'left'; buttons = 1; clickCount = 1 } | Out-Null
  Invoke-Cdp $Session 'Input.dispatchMouseEvent' @{ type = 'mouseReleased'; x = $x; y = $y; button = 'left'; buttons = 0; clickCount = 1 } | Out-Null
}

# Computed duration in seconds (longest animation or transition) of the first element matching $Selector; $null when none matches.
function Get-MotionSeconds($Session, [string] $Selector) {
  $json = $Selector | ConvertTo-Json -Compress
  Get-Value $Session @"
(() => {
  const e = document.querySelector($json);
  if (!e) return null;
  const s = getComputedStyle(e);
  const read = (v) => v.split(',').map((x) => (x.trim().endsWith('ms') ? parseFloat(x) / 1000 : parseFloat(x)));
  return Math.max(...read(s.animationDuration), ...read(s.transitionDuration));
})()
"@
}

# $null, or the first '<selector>: duration <d> s' outside the expected range: 0 < d < 0.5 normally, exactly 0 under reduced motion.
function Get-MotionProblem($Session, [string[]] $Selectors, [bool] $Reduced) {
  foreach ($selector in $Selectors) {
    $seconds = Get-MotionSeconds $Session $selector
    $text = if ($null -eq $seconds) { 'missing' } else { ([double]$seconds).ToString([Globalization.CultureInfo]::InvariantCulture) }
    $good = $null -ne $seconds -and $(if ($Reduced) { [double]$seconds -eq 0 } else { [double]$seconds -gt 0 -and [double]$seconds -lt $maxMotionSeconds })
    if (-not $good) { return "${selector}: duration $text s" }
  }
  $null
}

# Waits until the screencast has been quiet for $quietMs (and at least $minStepMs have passed), at most $maxStepMs.
function Wait-Settled($Session, [long] $StartedMs) {
  while ($true) {
    Wait-Cdp $Session 50
    $now = $clock.ElapsedMilliseconds
    if ($now - $StartedMs -ge $maxStepMs) { return }
    if ($now - $StartedMs -ge $minStepMs -and $now - $Session.LastArrivalMs -ge $quietMs) { return }
  }
}

# Runs $Act (a click), keeps the pictures it causes. Returns { Before; Frames } where Before is the hash of the rest before and Frames
# the pictures after, repeated neighbours merged and closer than $minGapMs thinned out; the last one is the rest after.
function Invoke-Step($Session, [scriptblock] $Act) {
  Wait-Cdp $Session 300
  $before = $Session.Last
  if ($null -eq $before) { Fail 'no picture of the viewer before the step' }
  $Session.Frames.Clear()
  $begin = $clock.ElapsedMilliseconds
  & $Act
  Wait-Settled $Session $begin
  $kept = [Collections.Generic.List[object]]::new()
  foreach ($frame in $Session.Frames) {
    if ($kept.Count -gt 0 -and $kept[$kept.Count - 1].Hash -eq $frame.Hash) { continue }
    $kept.Add($frame)
  }
  $thin = [Collections.Generic.List[object]]::new()
  for ($i = 0; $i -lt $kept.Count; $i++) {
    $last = $i -eq $kept.Count - 1
    if ($thin.Count -eq 0 -or $kept[$i].At - $thin[$thin.Count - 1].At -ge $minGapMs) { $thin.Add($kept[$i]) }
    elseif ($last) { $thin[$thin.Count - 1] = $kept[$i] }
  }
  [pscustomobject]@{ Before = $before; Frames = $thin }
}

function Get-StepHashes($Step) { @($Step.Before.Hash) + @($Step.Frames | ForEach-Object { $_.Hash }) }

# The rest picture must show the state: diagram marks it selected, the detail panel names it, the configuration panel highlights lines inside its block.
function Test-Rest($Session, [string] $Type, [string] $State, [string[]] $AllStates) {
  $dom = Get-Value $Session 'document.documentElement.outerHTML'
  if (-not (Test-Diagram $dom $AllStates $State)) { return "the diagram does not show $Type/$State selected" }
  $json = $State | ConvertTo-Json -Compress
  $guide = Get-Value $Session "document.getElementById('title').textContent"
  if ($guide -cne $State) { return "the detail panel shows '$guide', not $Type/$State" }
  $line = Get-Value $Session @"
(() => {
  const rows = [...document.querySelectorAll('#source .line')];
  const hit = rows.findIndex((r) => r.classList.contains('hl'));
  if (hit < 0) return document.querySelectorAll('#guide .mv').length === 0 ? 'ok' : 'no highlighted line';  // a state without moves has no lines to mark
  const name = $json;
  const src = (r) => (r.querySelector('.src') || r).textContent;
  const indent = (r) => src(r).length - src(r).trimStart().length;
  const own = rows.findIndex((r, i) => i < hit && src(r).trim() === name + ':');
  if (own < 0) return 'no line defines ' + name;
  for (let i = own + 1; i <= hit; i++) if (src(rows[i]).trim() !== '' && indent(rows[i]) <= indent(rows[own])) return 'the highlight lies outside the block of ' + name;
  return 'ok';
})()
"@
  if ($line -ne 'ok') { return "the configuration panel for $Type/${State}: $line" }
  $null
}

function Start-Browser([string] $BrowserPath, [int] $Port) {
  if (Test-Path -LiteralPath $profileDir) { Remove-Item -LiteralPath $profileDir -Recurse -Force }
  New-Item -ItemType Directory -Path $profileDir -Force | Out-Null
  $browserArguments = @('--headless=new', '--remote-debugging-port=0', "--user-data-dir=$profileDir", '--window-size=1280,800', '--hide-scrollbars',
    '--force-device-scale-factor=1', '--no-first-run', '--no-default-browser-check', 'about:blank')
  $child = Start-Child $BrowserPath $browserArguments
  $portFile = Join-Path $profileDir 'DevToolsActivePort'
  $deadline = [DateTime]::UtcNow.AddSeconds(30)
  while (-not (Test-Path -LiteralPath $portFile) -and [DateTime]::UtcNow -lt $deadline) {
    if ($child.Process.HasExited) { Fail "the browser exited at start (exit $($child.Process.ExitCode))" }
    Start-Sleep -Milliseconds 200
  }
  if (-not (Test-Path -LiteralPath $portFile)) { Fail 'the browser did not open a debugging port within 30 s' }
  $debugPort = [int]((Get-Content -LiteralPath $portFile -TotalCount 1).Trim())
  $http = [Net.Http.HttpClient]::new()
  try {
    $targets = $http.GetStringAsync("http://127.0.0.1:$debugPort/json/list").GetAwaiter().GetResult() | ConvertFrom-Json
  }
  finally { $http.Dispose() }
  $page = $targets | Where-Object { $_.type -eq 'page' } | Select-Object -First 1
  if (-not $page) { Fail 'the browser has no page to drive' }
  Write-Host "record-readme-gif: browser pid $($child.Process.Id), debugging port $debugPort on 127.0.0.1"
  Connect-Cdp $page.webSocketDebuggerUrl
}

function Start-Capture($Session) {
  Invoke-Cdp $Session 'Page.startScreencast' @{ format = 'png'; everyNthFrame = 1 } | Out-Null
  $Session.Frames.Clear()
  $Session.Last = $null
  Wait-Cdp $Session 1500
  if ($null -eq $Session.Last) {
    Write-Host 'record-readme-gif: no screencast frame arrived; polling Page.captureScreenshot instead'
    Invoke-Cdp $Session 'Page.stopScreencast' $null | Out-Null
    $Session.Mode = 'screenshot'
    Wait-Cdp $Session 100
  }
}

function Test-Wait($Session, [string] $Expression, [string] $What) {
  $deadline = [DateTime]::UtcNow.AddSeconds(30)
  while ([DateTime]::UtcNow -lt $deadline) {
    if (Test-Page $Session $Expression) { return }
    Start-Sleep -Milliseconds 200
  }
  Fail "$What did not appear within 30 s"
}

function Format-Seconds([double] $Seconds) { $Seconds.ToString('0.###', [Globalization.CultureInfo]::InvariantCulture) }

function Invoke-Recording {
  $python = Find-OnPath @('python', 'python3')
  if (-not $python) { Fail-Missing 'Python' }
  $ffmpeg = Find-OnPath @('ffmpeg')
  if (-not $ffmpeg) { Fail-Missing 'ffmpeg' }
  $browserPath = Find-Browser

  New-Item -ItemType Directory -Path $work -Force | Out-Null
  if (Test-Path $frames) { Remove-Item $frames -Recurse -Force }
  New-Item -ItemType Directory -Path $frames -Force | Out-Null
  if (Test-Path $tempGif) { Remove-Item $tempGif -Force }

  $pwsh = [Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
  $buildArguments = @('-NoProfile', '-File', (Join-Path $PSScriptRoot 'build-workflow-pages.ps1'), '-SiteOut', $site, '-PagesOut', $pages)
  if ($Aw) { $buildArguments += @('-Aw', ($Aw -join ',')) }
  & $pwsh @buildArguments
  if ($LASTEXITCODE -ne 0) { Fail "building the site failed (exit $LASTEXITCODE)" }

  $export = Get-Content -LiteralPath (Join-Path $site $exportPath) -Raw | ConvertFrom-Json
  $steps = @(foreach ($type in $export.types) { foreach ($state in $type.states) { [pscustomobject]@{ Type = $type.name; State = $state.name } } })
  if ($steps.Count -lt 2) { Fail "fewer than 2 states in $exportPath" }
  foreach ($type in $export.types) { Write-Host "record-readme-gif: $($type.name): $(@($type.states | ForEach-Object { $_.name }) -join ', ')" }
  $statesOf = @{}
  foreach ($type in $export.types) { $statesOf[$type.name] = @($type.states | ForEach-Object { $_.name }) }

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

  $session = Start-Browser $browserPath $port
  Invoke-Cdp $session 'Page.enable' $null | Out-Null
  Invoke-Cdp $session 'Emulation.setDeviceMetricsOverride' @{ width = 1280; height = 800; deviceScaleFactor = 1; mobile = $false } | Out-Null
  Invoke-Cdp $session 'Emulation.setEmulatedMedia' @{ features = @(@{ name = 'prefers-reduced-motion'; value = 'no-preference' }) } | Out-Null
  $first = $steps[0]
  Invoke-Cdp $session 'Page.navigate' @{ url = (Get-DeepLink $port $first.Type $first.State) } | Out-Null
  Test-Wait $session "document.querySelectorAll('#diagram .node').length >= $($steps.Count) && document.querySelectorAll('#diagram .route').length > 0" 'the diagram'
  Start-Capture $session
  Wait-Cdp $session 800

  $problem = Test-Rest $session $first.Type $first.State $statesOf[$first.Type]
  if ($problem) { Fail $problem }

  # entries: picture bytes with the time it shows (milliseconds; $null = a rest)
  $entries = [Collections.Generic.List[object]]::new()
  $entries.Add([pscustomobject]@{ Bytes = $session.Last.Bytes; Ms = $null })
  $stepCount = 0
  $extraStep = [pscustomobject]@{ Type = $first.Type; State = $first.State }  # the way back to the first state closes the loop
  $walk = @($steps | Select-Object -Skip 1) + @($extraStep)
  for ($n = 0; $n -lt $walk.Count; $n++) {
    $step = $walk[$n]
    $previous = if ($n -eq 0) { $first } else { $walk[$n - 1] }
    $label = "$($previous.Type)/$($previous.State) -> $($step.Type)/$($step.State)"
    $selector = 'g.node[aria-label="State ' + $step.State + '"]'
    $result = Invoke-Step $session { Click-Element $session $selector }
    $problem = Get-TransitionProblem (Get-StepHashes $result) $label
    if ($problem) { Fail $problem }
    $problem = Test-Rest $session $step.Type $step.State $statesOf[$step.Type]
    if ($problem) { Fail $problem }
    $pictures = @($result.Frames)
    $rest = $pictures[$pictures.Count - 1]
    for ($i = 0; $i -lt $pictures.Count - 1; $i++) {
      $delay = [Math]::Min($maxDelayMs, [Math]::Max($minDelayMs, $pictures[$i + 1].At - $pictures[$i].At))
      $entries.Add([pscustomobject]@{ Bytes = $pictures[$i].Bytes; Ms = $delay })
    }
    $isLoopBack = $n -eq $walk.Count - 1
    if (-not $isLoopBack) { $entries.Add([pscustomobject]@{ Bytes = $rest.Bytes; Ms = $null }) }
    $stepCount++
    Write-Host "record-readme-gif: $label : $($pictures.Count - 1) in-between pictures"

    if ($n -eq 0) {
      $problem = Get-MotionProblem $session @('#guide > *', '.node.selected-in .box', '.code .line.hl') $false
      if ($problem) { Fail "motion: $problem" }
    }
  }

  # A role filter dims the rest of the diagram: its fade is probed, then the filter is switched off again.
  Click-Element $session '.role-btn'
  Wait-Cdp $session 100
  $problem = Get-MotionProblem $session @('.faded-in, .faded-out') $false
  if ($problem) { Fail "motion: $problem" }
  Wait-Cdp $session 400
  Click-Element $session '.role-btn'
  Wait-Cdp $session 400

  # An action pick unfolds its card: probe it, then the reduced-motion run on a state click and an action pick.
  Click-Element $session '.mv .move-pick'
  Wait-Cdp $session 100
  $problem = Get-MotionProblem $session @('.mv.sel-in .body') $false
  if ($problem) { Fail "motion: $problem" }
  Wait-Cdp $session 400

  Invoke-Cdp $session 'Emulation.setEmulatedMedia' @{ features = @(@{ name = 'prefers-reduced-motion'; value = 'reduce' }) } | Out-Null
  $second = $steps[1]
  $reducedLabel = "$($first.Type)/$($first.State) -> $($second.Type)/$($second.State) with reduced motion"
  $result = Invoke-Step $session { Click-Element $session ('g.node[aria-label="State ' + $second.State + '"]') }
  $middle = @($result.Frames | Select-Object -SkipLast 1 | Where-Object { $_.Hash -ne $result.Before.Hash })
  if ($middle.Count -gt 0) { Fail "reduced motion still shows $($middle.Count) in-between picture(s) for $reducedLabel" }
  $problem = Get-MotionProblem $session @('#guide > *', '.code .line.hl') $true
  if ($problem) { Fail "reduced motion: $problem" }
  Click-Element $session '.mv .move-pick'
  Wait-Cdp $session 300
  $problem = Get-MotionProblem $session @('.mv.sel-in .body') $true
  if ($problem) { Fail "reduced motion: $problem" }
  Invoke-Cdp $session 'Page.stopScreencast' $null | Out-Null
  $session.Ws.Dispose()

  # Encode: one numbered PNG per entry, then a concat list with each picture's time.
  $culture = [Globalization.CultureInfo]::InvariantCulture
  $list = [Collections.Generic.List[string]]::new()
  $index = 0
  foreach ($entry in $entries) {
    $index++
    $png = Join-Path $frames ('{0:000}.png' -f $index)
    [IO.File]::WriteAllBytes($png, $entry.Bytes)
    $seconds = if ($null -eq $entry.Ms) { $secondsPerState } else { $entry.Ms / 1000.0 }
    $list.Add("file '$($png.Replace('\', '/').Replace("'", "'\''"))'")
    $list.Add('duration ' + $seconds.ToString('0.###', $culture))
  }
  $list.Add($list[$list.Count - 2])  # the concat demuxer ignores the duration of the last file
  $listPath = Join-Path $work 'frames.txt'
  [IO.File]::WriteAllText($listPath, ($list -join "`n") + "`n", [Text.UTF8Encoding]::new($false))

  $filter = 'settb=1/100,split[a][b];[a]palettegen=stats_mode=diff[p];[b][p]paletteuse=diff_mode=rectangle'
  $encode = Start-Child $ffmpeg @('-hide_banner', '-loglevel', 'error', '-y', '-f', 'concat', '-safe', '0', '-i', $listPath, '-filter_complex', $filter, '-fps_mode', 'vfr', '-loop', '0', '-f', 'gif', $tempGif)
  Wait-Child $encode 'ffmpeg'
  if ($encode.Process.ExitCode -ne 0) { Fail "ffmpeg failed (exit $($encode.Process.ExitCode)): $($encode.Err.GetAwaiter().GetResult().Trim())" }

  $size = (Get-Item -LiteralPath $tempGif).Length
  if ($size -ge $maxGifBytes) { Fail "GIF is $size bytes, limit is $maxGifBytes (kept at $tempGif)" }

  New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
  Move-Item -LiteralPath $tempGif -Destination $target -Force
  Write-Host "record-readme-gif: wrote $targetDisplay ($size bytes, $($steps.Count) states, $($entries.Count) pictures, $stepCount step changes, $($session.Mode))"
}

if ($MyInvocation.InvocationName -ne '.') {
  $exit = 0
  try { Invoke-Recording }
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
}
