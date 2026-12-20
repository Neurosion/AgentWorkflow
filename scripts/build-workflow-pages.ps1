# Regenerates the workflow pages: per shipped workflow (samples/*.workflow.yaml and samples/features/*.workflow.yaml) one repository
# page (the sample path with .yaml swapped for .md, so no page can collide with the README.md index) under -PagesOut (GitHub renders its Mermaid) and the export JSON under -SiteOut/workflows.
# All or nothing: everything is built in artifacts/workflow-pages.staging first. Any failure names the workflow file, exits 1 and leaves
# the outputs as they were. On success the outputs are replaced, so pages of removed samples disappear.
# The site (-SiteOut) gets the export JSON, workflows/index.html (one entry per workflow, each opening in the viewer), a byte copy of -Viewer under viewer/ and a root index.html redirecting to workflows/.
# Output is deterministic: ordinal path order, LF, UTF-8 without BOM, no timestamps.
[CmdletBinding()]
param(
  # Command that runs aw, e.g. dotnet,<path>/AgentWorkflow.Cli.dll. Empty: $env:AW split on spaces; still empty: build the Release CLI once.
  [string[]] $Aw,
  [string] $Samples = (Join-Path $PSScriptRoot '..\samples'),
  [string] $Commands = (Join-Path $PSScriptRoot '..\samples\commands.yaml'),
  [string] $PagesOut = (Join-Path $PSScriptRoot '..\docs\workflows'),
  [string] $SiteOut = (Join-Path $PSScriptRoot '..\artifacts\site'),
  [string] $Viewer = (Join-Path $PSScriptRoot '..\viewer'),
  [string] $SiteUrl = 'https://neurosion.github.io/AgentWorkflow/'
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$staging = Join-Path $repoRoot 'artifacts/workflow-pages.staging'
$utf8 = [Text.UTF8Encoding]::new($false)

function Stop-Build([string] $message) {
  [Console]::Error.WriteLine("build-workflow-pages: $message")
  exit 1
}

function Resolve-AwCommand {
  $parts = @($Aw | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
  if ($parts.Count -eq 0 -and $env:AW) { $parts = @($env:AW -split ' ' | Where-Object { $_ }) }
  if ($parts.Count -eq 0) {
    $project = Join-Path $repoRoot 'src/AgentWorkflow.Cli'
    & dotnet build $project -c Release --nologo -v q | Out-Null
    if ($LASTEXITCODE -ne 0) { Stop-Build "building $project failed" }
    $parts = @('dotnet', (Join-Path $project 'bin/Release/net10.0/AgentWorkflow.Cli.dll'))
  }
  , $parts
}

# Runs aw; returns exit code, stdout lines and stderr lines.
function Invoke-Aw([string[]] $Command, [string[]] $Arguments) {
  $merged = & $Command[0] @($Command | Select-Object -Skip 1) @Arguments 2>&1
  $code = $LASTEXITCODE
  $errors = @($merged | Where-Object { $_ -is [Management.Automation.ErrorRecord] } | ForEach-Object { "$_" })
  $lines = @($merged | Where-Object { $_ -isnot [Management.Automation.ErrorRecord] } | ForEach-Object { "$_" })
  [pscustomobject]@{ Exit = $code; Out = $lines; Err = $errors }
}

function Write-Text([string] $Path, [string] $Text) {
  $folder = Split-Path $Path -Parent
  if (-not (Test-Path $folder)) { New-Item -ItemType Directory -Path $folder -Force | Out-Null }
  [IO.File]::WriteAllText($Path, $Text, $utf8)
}

# Replaces each target folder with its staged folder. A failed move puts the old folders back.
function Install-Staged([object[]] $Pairs) {
  $backup = Join-Path $staging 'old'
  $moved = [Collections.Generic.List[object]]::new()
  try {
    $index = 0
    foreach ($pair in $Pairs) {
      $old = Join-Path $backup ($index++)
      $had = Test-Path $pair.Target
      if ($had) { New-Item -ItemType Directory -Path $backup -Force | Out-Null; Move-Item $pair.Target $old }
      $moved.Add([pscustomobject]@{ Target = $pair.Target; Old = $old; Had = $had; Done = $false })
      $parent = Split-Path $pair.Target -Parent
      if (-not (Test-Path $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
      Move-Item $pair.Staged $pair.Target
      $moved[$moved.Count - 1].Done = $true
    }
  }
  catch {
    foreach ($entry in $moved) {
      if ($entry.Done -and (Test-Path $entry.Target)) { Remove-Item $entry.Target -Recurse -Force }
      if ($entry.Had -and (Test-Path $entry.Old)) { Move-Item $entry.Old $entry.Target }
    }
    Stop-Build "installing outputs failed: $($_.Exception.Message)"
  }
}

$viewerRoot = [IO.Path]::GetFullPath($Viewer).TrimEnd('\', '/')
if (-not (Test-Path (Join-Path $viewerRoot 'index.html') -PathType Leaf)) { Stop-Build "no viewer index.html under viewer folder $viewerRoot" }
$samplesRoot = [IO.Path]::GetFullPath($Samples).TrimEnd('\', '/')
$files = @(
  @(Get-ChildItem -Path $samplesRoot -Filter '*.workflow.yaml' -File -ErrorAction SilentlyContinue) +
  @(Get-ChildItem -Path (Join-Path $samplesRoot 'features') -Filter '*.workflow.yaml' -File -ErrorAction SilentlyContinue)
)
if ($files.Count -eq 0) { Stop-Build "no *.workflow.yaml files under samples folder $samplesRoot" }

$workflows = @($files | ForEach-Object {
    $relative = $_.FullName.Substring($samplesRoot.Length + 1).Replace('\', '/')
    [pscustomobject]@{ Path = $_.FullName; Source = "samples/$relative"; Page = $relative.Substring(0, $relative.Length - '.workflow.yaml'.Length); File = $relative.Substring(0, $relative.Length - '.yaml'.Length) + '.md' }
  })
$keys = [string[]]@($workflows | ForEach-Object { $_.Page })
$order = [string[]]@($keys | ForEach-Object { $_ })
[Array]::Sort($keys, $order, [StringComparer]::Ordinal)
$workflows = @($keys | ForEach-Object { $key = $_; $workflows | Where-Object { $_.Page -eq $key } })

$awCommand = Resolve-AwCommand
$awText = $awCommand -join ' '
$site = $SiteUrl.TrimEnd('/') + '/'

if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
New-Item -ItemType Directory -Path $staging | Out-Null
try {
  $pagesStage = Join-Path $staging 'pages'
  $jsonStage = Join-Path $staging 'site/workflows'
  New-Item -ItemType Directory -Path $pagesStage, $jsonStage | Out-Null
  $entries = [Collections.Generic.List[object]]::new()

  foreach ($workflow in $workflows) {
    $jsonPath = Join-Path $jsonStage ($workflow.Page + '.json')
    New-Item -ItemType Directory -Path (Split-Path $jsonPath -Parent) -Force | Out-Null
    $export = $null
    $diagram = $null
    try {
      $export = Invoke-Aw $awCommand @('export-workflow', '--file', $workflow.Path, '--out', $jsonPath, '--commands', $Commands)
      if ($export.Exit -eq 0) { $diagram = Invoke-Aw $awCommand @('diagram', '--file', $workflow.Path, '--layout', 'split', '--commands', $Commands) }
    }
    catch { Stop-Build "$($workflow.Source): $($_.Exception.Message) [aw command: $awText]" }
    $failed = if ($export.Exit -ne 0) { $export } elseif ($diagram.Exit -ne 0) { $diagram } else { $null }
    if ($failed) {
      $detail = (@($failed.Err) + @($failed.Out) | Where-Object { $_ }) -join '; '
      Stop-Build "$($workflow.Source): $detail [aw command: $awText]"
    }

    $model = [IO.File]::ReadAllText($jsonPath) | ConvertFrom-Json
    $segments = $workflow.Page.Split('/').Count
    $up = '../' * ($segments + 1)
    $roles = @($model.roles | ForEach-Object { "- $_" })
    $lines = @(
      "<!-- Generated by scripts/build-workflow-pages.ps1 from $($workflow.Source). Do not edit; rerun the script. -->",
      "# $($model.workflow.id)",
      '',
      "Source: [$($workflow.Source)]($up$($workflow.Source))",
      '',
      "[Open in the interactive viewer]($($site)viewer/index.html?url=../workflows/$($workflow.Page).json)",
      '',
      '## Roles',
      ''
    ) + $roles + @('') + @(($diagram.Out -join "`n").TrimEnd())
    Write-Text (Join-Path $pagesStage $workflow.File) (($lines -join "`n") + "`n")
    $entries.Add([pscustomobject]@{ File = $workflow.File; Title = $model.workflow.id; Page = $workflow.Page; Source = $workflow.Source })
  }

  $index = @(
    '<!-- Generated by scripts/build-workflow-pages.ps1. Do not edit; rerun the script. -->',
    '# Workflows',
    '',
    'One page per shipped workflow, generated from `samples/`.',
    ''
  ) + @($entries | ForEach-Object { "- [$($_.Title)]($($_.File))" })
  Write-Text (Join-Path $pagesStage 'README.md') (($index -join "`n") + "`n")

  $siteStage = Join-Path $staging 'site'
  $items = @($entries | ForEach-Object {
      $href = [Net.WebUtility]::HtmlEncode("../viewer/index.html?url=../workflows/$($_.Page).json")
      "    <li><a href=`"$href`">$([Net.WebUtility]::HtmlEncode($_.Title))</a> <code>$([Net.WebUtility]::HtmlEncode($_.Source))</code></li>"
    })
  $listing = @(
    '<!doctype html>',
    '<html lang="en">',
    '<head>',
    '  <meta charset="utf-8">',
    '  <title>Workflows</title>',
    '</head>',
    '<body>',
    '  <!-- Generated by scripts/build-workflow-pages.ps1. Do not edit; rerun the script. -->',
    '  <h1>Workflows</h1>',
    '  <p>Each entry opens in the interactive viewer.</p>',
    '  <ul>'
  ) + $items + @('  </ul>', '</body>', '</html>')
  Write-Text (Join-Path $jsonStage 'index.html') (($listing -join "`n") + "`n")
  Write-Text (Join-Path $siteStage 'index.html') ("<!doctype html>`n<html lang=`"en`">`n<head>`n  <meta charset=`"utf-8`">`n  <meta http-equiv=`"refresh`" content=`"0; url=workflows/`">`n  <title>Workflows</title>`n</head>`n<body>`n  <a href=`"workflows/`">Workflows</a>`n</body>`n</html>`n")
  Copy-Item $viewerRoot (Join-Path $siteStage 'viewer') -Recurse

  $siteFull = [IO.Path]::GetFullPath($SiteOut)
  Install-Staged @(
    [pscustomobject]@{ Staged = $pagesStage; Target = [IO.Path]::GetFullPath($PagesOut) },
    [pscustomobject]@{ Staged = $jsonStage; Target = (Join-Path $siteFull 'workflows') },
    [pscustomobject]@{ Staged = (Join-Path $siteStage 'viewer'); Target = (Join-Path $siteFull 'viewer') },
    [pscustomobject]@{ Staged = (Join-Path $siteStage 'index.html'); Target = (Join-Path $siteFull 'index.html') }
  )
}
finally {
  if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
}
exit 0
