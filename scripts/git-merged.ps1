# Dot-sourced merge test shared by scripts that need to know whether a branch's work is already on another.

# Merged = -Ref is an ancestor of -Into, or every commit has a patch-equivalent on -Into and merging -Ref adds nothing.
function Test-Merged([string]$Repo, [string]$Ref, [string]$Into) {
    git -C $Repo merge-base --is-ancestor $Ref $Into 2>$null
    if ($LASTEXITCODE -eq 0) { return $true }
    $cherry = @(git -C $Repo cherry $Into $Ref 2>$null)
    if ($LASTEXITCODE -ne 0 -or @($cherry | Where-Object { $_ -like '+*' }).Count -gt 0) { return $false }
    $intoTree = git -C $Repo rev-parse "$Into^{tree}" 2>$null | Select-Object -First 1
    $tree = @(git -C $Repo merge-tree --write-tree $Into $Ref 2>$null)
    $LASTEXITCODE -eq 0 -and $tree.Count -gt 0 -and "$($tree[0])".Trim() -eq $intoTree
}
