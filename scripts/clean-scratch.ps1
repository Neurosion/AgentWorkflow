<#
.SYNOPSIS
  Empties the agent scratch directory (mutation copies, throwaway worktrees) in one action.
.DESCRIPTION
  Removes the contents of the scratch directory, never the directory itself or anything beside it.
  Refuses any directory not named 'scratch'. Prunes git worktree records left dangling by the removal.
#>
[CmdletBinding()]
param(
    [string]$ScratchDir = (Join-Path $PSScriptRoot '..\agents\scratch')
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $ScratchDir -PathType Container)) { return }
$resolved = (Resolve-Path -LiteralPath $ScratchDir).Path.TrimEnd('\', '/')
if ((Split-Path $resolved -Leaf) -ne 'scratch') { throw "Refusing to clean '$resolved': not a 'scratch' directory." }

Get-ChildItem -LiteralPath $resolved -Force | Remove-Item -Recurse -Force
git -C $PSScriptRoot worktree prune
