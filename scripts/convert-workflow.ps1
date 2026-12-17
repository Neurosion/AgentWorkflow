<#
.SYNOPSIS
    Converts a workflow YAML to the `parts:` table: one-time cut, idempotent.
.DESCRIPTION
    - Root `fields:` entries become parts (text -> {type: string}, number -> {type: number}, flag -> {type: boolean}).
    - Root `criteria:` is removed; a `criteria` part is declared when the workflow uses criteria.
    - Every field the workflow writes gets a part: title (plus `label: title`), tags, scope, links, criteria,
      literal `set-field` names, and the properties of child entries in the output schemas it files children from.
    - Move output keys `title`, `sections`, `edit` and `relations` go: a section becomes a markdown part named by its key, a
      `relations` kind a link part (the schema's `relations: {k: [...]}` flattens to `k`), a non-replace `edit` mode a `bind:`
      entry. The schema property of the part's name then writes it. An output without a schema gets a generated one under
      schemas/. Other part-named schema properties get `bind: {p: null}`, so no move writes a part it did not write before.
    - Type `facets:` become `holds:` (min/max -> minItems/maxItems); output `items: [t]` becomes `children: {items: {types: [t]}}`;
      output `feedback` / `criteria-of` become `review: {covers?, of?, findings}`; `file-scope: true` becomes `file-scope: scope`;
      set-scope, has-section, set-section, has-tag, add-tag, add-criterion and has-criteria become part-has / part-add / part-set.
      A `facet:` guard, remove-tag and a child entry's `sections` map are flagged for hand conversion (a child writes each
      section as its own markdown part property).
    - State `context: {sections: [...], parent: [...]}` becomes `context: {parts: [...], parent: [...]}`, each heading replaced
      by the name of the part it titles (a name that already is a part stays).
    - Parts already declared are kept as written. Running it again changes nothing.
    Line based: it edits root blocks only and leaves the rest of the file (comments, order, layout) as it is.
.EXAMPLE
    pwsh scripts/convert-workflow.ps1 samples/default.workflow.yaml
    Get-ChildItem samples -Recurse -Filter *.workflow.yaml | ForEach-Object { pwsh scripts/convert-workflow.ps1 $_.FullName }
#>
param(
    [Parameter(Mandatory = $true, Position = 0)][string]$Path
)

$ErrorActionPreference = 'Stop'

$file = (Resolve-Path -LiteralPath $Path).Path
$text = [IO.File]::ReadAllText($file)
$newline = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }
$lines = [Collections.Generic.List[string]]::new()
$lines.AddRange([string[]]($text -split '\r?\n'))

$templates = [ordered]@{
    'title'      = '{type: string, pattern: "\\S", title: Title}'
    'links'      = '{type: object, additionalProperties: {type: array, items: {type: string}}}'
    'tags'       = '{type: array, items: {type: string}, uniqueItems: true, aw-edit: {replace: set, append: union}}'
    'scope'      = '{type: array, items: {type: string, pattern: "^(?![/\\\\]|[A-Za-z]:)(?!(.*[/\\\\])?\\.\\.([/\\\\]|$)).+$"}}'
    'depends-on' = '{type: array, items: {type: string}, aw-link: depends-on}'
}
$criteriaPart = @(
    '  criteria:',
    '    title: Acceptance Criteria',
    '    type: array',
    '    items:',
    '      type: object',
    '      additionalProperties: false',
    '      required: [id, text]',
    '      properties: {id: {type: string, pattern: "^AC[1-9][0-9]*$"}, text: {type: string, pattern: "\\S"}}',
    '    aw-key: id',
    '    aw-mint: {key: id, prefix: AC, shorthand: text}',
    '    aw-edit: {replace: set, append: concat, patch: {upsert-by: id, existing: true}}'
)
$kinds = @{ 'text' = '{type: string}'; 'number' = '{type: number}'; 'flag' = '{type: boolean}' }

# A root block: the key line and every following line that is blank, a comment or indented.
function Find-Block([string]$key) {
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match "^$([regex]::Escape($key)):(\s|$)") {
            $end = $i + 1
            while ($end -lt $lines.Count -and ($lines[$end] -match '^\s' -or $lines[$end] -eq '')) { $end++ }
            # Trailing blank lines belong to the gap, not the block.
            while ($end - 1 -gt $i -and $lines[$end - 1].Trim() -eq '') { $end-- }
            return @{ Start = $i; End = $end }
        }
    }
    return $null
}

function Block-Entries([hashtable]$block) {
    $entries = [ordered]@{}
    $head = $lines[$block.Start] -replace '^[^:]+:\s*', ''
    if ($head -match '^\{(.*)\}\s*(#.*)?$') {
        foreach ($pair in ($Matches[1] -split ',')) { if ($pair -match '^\s*([^:\s]+)\s*:\s*(.*?)\s*$') { $entries[$Matches[1]] = $Matches[2] } }
    }
    for ($i = $block.Start + 1; $i -lt $block.End; $i++) {
        if ($lines[$i] -match '^  ([^\s#:][^:]*):\s*(.*?)\s*$') { $entries[$Matches[1]] = $Matches[2] }
    }
    return $entries
}

function Remove-Block([string]$key) {
    $block = Find-Block $key
    if ($null -ne $block) {
        $lines.RemoveRange($block.Start, $block.End - $block.Start)
        # Do not leave two blank lines where the block was.
        if ($block.Start -gt 0 -and $block.Start -lt $lines.Count -and $lines[$block.Start] -eq '' -and $lines[$block.Start - 1] -eq '') { $lines.RemoveAt($block.Start) }
    }
    return $block
}

# Properties of the child entries an output schema files (`items`), through $ref, allOf, anyOf and oneOf.
function Child-Properties([string]$schemaPath) {
    $found = [Collections.Generic.List[object]]::new()
    if (-not (Test-Path -LiteralPath $schemaPath)) { return $found }
    $doc = Get-Content -Raw -LiteralPath $schemaPath | ConvertFrom-Json
    $resolve = {
        param($node)
        if ($null -eq $node) { return $null }
        $ref = $node.PSObject.Properties['$ref']
        if ($ref -and $ref.Value -like '#/*') {
            $target = $doc
            foreach ($seg in $ref.Value.Substring(2) -split '/') { $target = $target.PSObject.Properties[$seg].Value }
            return & $resolve $target
        }
        return $node
    }
    $walk = {
        param($node)
        $node = & $resolve $node
        if ($null -eq $node -or $node -isnot [psobject]) { return }
        foreach ($k in 'allOf', 'anyOf', 'oneOf') { if ($node.PSObject.Properties[$k]) { foreach ($n in $node.$k) { & $walk $n } } }
        if ($node.PSObject.Properties['properties']) {
            foreach ($p in $node.properties.PSObject.Properties) { $found.Add(@{ Name = $p.Name; Schema = (& $resolve $p.Value) }) }
        }
    }
    $items = $doc.properties.PSObject.Properties['items']
    if ($items) { & $walk ((& $resolve $items.Value).items) }
    return $found
}

$parts = [ordered]@{}

# 1. Root `fields:` -> parts; root `criteria:` goes.
$fieldsBlock = Find-Block 'fields'
if ($null -ne $fieldsBlock) {
    foreach ($e in (Block-Entries $fieldsBlock).GetEnumerator()) {
        $kind = if ($kinds.ContainsKey($e.Value)) { $kinds[$e.Value] } else { $kinds['text'] }
        $parts[$e.Key] = $kind
    }
    [void](Remove-Block 'fields')
}
$hadCriteria = $null -ne (Remove-Block 'criteria')

# 2. Move output: the keys `title`, `sections`, `edit` and `relations` go. Each part the output wrote is then written by the move
#    schema property of the same name: sections become markdown parts, `relations` kinds become link parts (the schema's
#    `relations: {k: [...]}` flattens to `k`), a non-replace `edit` mode becomes `bind:`. An output without a schema gets one.
#    So no move starts writing a part it did not write before, every other part-named schema property gets `bind: {p: null}`.
$dir = Split-Path -Parent $file
$stem = [IO.Path]::GetFileName($file) -replace '\.workflow\.ya?ml$', '' -replace '\.ya?ml$', ''
$outputs = [Collections.Generic.List[object]]::new()
$sectionParts = [ordered]@{}
$linkKinds = [Collections.Generic.List[string]]::new()
$sawTitle = $false

function Indent([string]$line) { return ($line -replace '^(\s*).*$', '$1').Length }

# Flow-map entries `k: v` at depth 0 of `{...}` text (v may itself be a flow map or list).
function Flow-Entries([string]$inner) {
    $entries = [ordered]@{}
    $depth = 0; $start = 0
    $parts = [Collections.Generic.List[string]]::new()
    for ($i = 0; $i -lt $inner.Length; $i++) {
        $ch = $inner[$i]
        if ($ch -in '{', '[') { $depth++ } elseif ($ch -in '}', ']') { $depth-- }
        elseif ($ch -eq ',' -and $depth -eq 0) { $parts.Add($inner.Substring($start, $i - $start)); $start = $i + 1 }
    }
    $parts.Add($inner.Substring($start))
    foreach ($p in $parts) { if ($p -match '^\s*([^:\s]+)\s*:\s*(.*?)\s*$') { $entries[$Matches[1]] = $Matches[2] } }
    return $entries
}

function Flow-Text($entries) { return '{' + (($entries.GetEnumerator() | ForEach-Object { "$($_.Key): $($_.Value)" }) -join ', ') + '}' }

function List-Items([string]$text) {
    $t = $text.Trim()
    if ($t -match '^\[(.*)\]$') { return @($Matches[1] -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ }) }
    return @($t)
}

# Text of the `{...}` that opens at $open in $line (one line), or $null.
function Brace-End([string]$line, [int]$open) {
    $depth = 0
    for ($i = $open; $i -lt $line.Length; $i++) {
        if ($line[$i] -eq '{') { $depth++ } elseif ($line[$i] -eq '}') { $depth--; if ($depth -eq 0) { return $i } }
    }
    return -1
}

# Names of the keys above line $at, nearest last, skipping the structural ones.
function Owner([int]$at) {
    $names = [Collections.Generic.List[string]]::new()
    $line = $lines[$at]
    if ($line -match '^\s*-?\s*([\w-]+):\s*\{.*\boutput:') { $names.Add($Matches[1]) }
    $ind = Indent $line
    for ($i = $at - 1; $i -ge 0 -and $ind -gt 0; $i--) {
        if ($lines[$i].Trim() -eq '' -or $lines[$i] -match '^\s*#') { continue }
        $li = Indent $lines[$i]
        if ($li -lt $ind -and $lines[$i] -match '^\s*([\w-]+):') { $names.Insert(0, $Matches[1]); $ind = $li }
    }
    return (@($names | Where-Object { $_ -notin 'types', 'states', 'actions', 'output' }) -join '-')
}

for ($i = 0; $i -lt $lines.Count; $i++) {
    $line = $lines[$i]
    if ($line -match '^\s*#') { continue }
    $o = $null
    $m = [regex]::Match($line, '\boutput:\s*\{')
    if ($m.Success) {
        $open = $m.Index + $m.Length - 1
        $close = Brace-End $line $open
        if ($close -lt 0) { continue }
        $o = @{ Line = $i; Inline = $true; Open = $open; Close = $close; Entries = (Flow-Entries $line.Substring($open + 1, $close - $open - 1)) }
    }
    elseif ($line -match '^(\s*)output:\s*(#.*)?$') {
        $ind = $Matches[1].Length
        $end = $i + 1
        while ($end -lt $lines.Count -and ($lines[$end].Trim() -eq '' -or (Indent $lines[$end]) -gt $ind)) { $end++ }
        while ($end - 1 -gt $i -and $lines[$end - 1].Trim() -eq '') { $end-- }
        $entries = [ordered]@{}
        $childIndent = $null
        for ($j = $i + 1; $j -lt $end; $j++) {
            if ($lines[$j] -match '^(\s*)([\w-]+):\s*(.*?)\s*(#.*)?$' -and ($null -eq $childIndent -or $Matches[1].Length -eq $childIndent)) {
                $childIndent = $Matches[1].Length; $entries[$Matches[2]] = $Matches[3]
            }
        }
        $o = @{ Line = $i; Inline = $false; End = $end; ChildIndent = $childIndent; Entries = $entries }
    }
    if ($null -eq $o) { continue }
    $o.Written = [Collections.Generic.List[string]]::new()
    $o.Binds = [ordered]@{}
    $o.Relations = @()
    $o.Removed = @()
    $o.Generated = $false
    $o.AddBind = $false
    foreach ($k in @($o.Entries.Keys)) {
        $v = $o.Entries[$k]
        switch ($k) {
            'title' { if ($v -eq 'true') { $script:sawTitle = $true; $o.Written.Add('title') }; $o.Removed += $k }
            'sections' {
                foreach ($e in (Flow-Entries ($v.Trim().TrimStart('{').TrimEnd('}'))).GetEnumerator()) {
                    $o.Written.Add($e.Key)
                    if ($sectionParts.Contains($e.Key) -and $sectionParts[$e.Key] -ne $e.Value) { Write-Warning "$Path`: section '$($e.Key)' has two headings ('$($sectionParts[$e.Key])', '$($e.Value)'); the part keeps the first" }
                    elseif (-not $sectionParts.Contains($e.Key)) { $sectionParts[$e.Key] = $e.Value }
                }
                $o.Removed += $k
            }
            'edit' {
                foreach ($e in (Flow-Entries ($v.Trim().TrimStart('{').TrimEnd('}'))).GetEnumerator()) {
                    $o.Written.Add($e.Key)
                    if ($e.Value -ne 'replace') { $o.Binds[$e.Key] = "{part: $($e.Key), mode: $($e.Value)}" }
                }
                $o.Removed += $k
            }
            'relations' {
                $o.Relations = @(List-Items $v)
                foreach ($kind in $o.Relations) { $o.Written.Add($kind); if (-not $linkKinds.Contains($kind)) { $linkKinds.Add($kind) } }
                $o.Removed += $k
            }
        }
    }
    $o.Owner = Owner $i
    $outputs.Add($o)
}

$converting = @($outputs | Where-Object { $_.Removed.Count -gt 0 }).Count -gt 0
if ($converting) {
    $writeJson = { param($path, $doc) [IO.File]::WriteAllText($path, ($doc | ConvertTo-Json -Depth 64) + "`n", [Text.UTF8Encoding]::new($false)) }
    # Parts the converted workflow declares: what it declared, what the earlier steps add, and the output parts.
    $partsNow = [Collections.Generic.HashSet[string]]::new([string[]]@($parts.Keys))
    $pb = Find-Block 'parts'
    if ($null -ne $pb) { foreach ($k in (Block-Entries $pb).Keys) { [void]$partsNow.Add($k) } }
    if ($sawTitle) { [void]$partsNow.Add('title') }
    foreach ($k in $sectionParts.Keys) { [void]$partsNow.Add($k) }
    foreach ($k in $linkKinds) { [void]$partsNow.Add($k) }
    if ($hadCriteria -or ($text -match '\bcriteri(a|on)\b')) { [void]$partsNow.Add('criteria') }
    $lb = Find-Block 'label'
    $labelPart = if ($null -ne $lb) { ($lines[$lb.Start] -replace '^label:\s*', '').Trim() } else { 'title' }

    # Bottom-up, so line numbers above stay valid.
    foreach ($o in ($outputs | Sort-Object { $_.Line } -Descending)) {
        $schemaRel = if ($o.Entries.Contains('schema')) { $o.Entries['schema'].Trim('"', "'") } else { $null }
        $schemaPath = if ($schemaRel) { Join-Path $dir $schemaRel } else { $null }
        if ($null -eq $schemaRel -and $o.Written.Count -gt 0) {
            # No schema: one that takes the properties the output wrote. A create always takes its label part and requires it.
            $schemaRel = "schemas/$stem.$($o.Owner).json"
            $schemaPath = Join-Path $dir $schemaRel
            $props = [ordered]@{}
            $isCreate = $o.Owner -match '(^|-)create$'
            if ($isCreate) { $props[$labelPart] = [ordered]@{ type = 'string' } }
            foreach ($w in $o.Written) { $props[$w] = [ordered]@{ type = 'string' } }
            $gen = [ordered]@{ type = 'object'; additionalProperties = $false }
            if ($isCreate) { $gen.required = @($labelPart) }
            $gen.properties = $props
            if (-not (Test-Path -LiteralPath $schemaPath)) {
                New-Item -ItemType Directory -Force (Split-Path -Parent $schemaPath) | Out-Null
                & $writeJson $schemaPath $gen
                Write-Output "schema written: $schemaRel"
            }
            $o.Entries.Insert(0, 'schema', $schemaRel)
            $o.Generated = $true
        }
        $unbind = [Collections.Generic.List[string]]::new()
        if ($schemaPath -and (Test-Path -LiteralPath $schemaPath)) {
            $doc = Get-Content -Raw -LiteralPath $schemaPath | ConvertFrom-Json
            $changed = $false
            if ($o.Relations.Count -gt 0 -and $doc.properties -and $doc.properties.PSObject.Properties['relations']) {
                $rel = $doc.properties.relations
                foreach ($kind in $o.Relations) {
                    $frag = if ($rel.properties -and $rel.properties.PSObject.Properties[$kind]) { $rel.properties.$kind } else { [pscustomobject]@{ type = 'array'; items = [pscustomobject]@{ type = 'string' } } }
                    $doc.properties | Add-Member -NotePropertyName $kind -NotePropertyValue $frag -Force
                }
                $doc.properties.PSObject.Properties.Remove('relations')
                if ($doc.PSObject.Properties['required']) {
                    # A required `relations` keeps its required kinds required once flattened.
                    $lifted = if ($doc.required -contains 'relations' -and $rel.PSObject.Properties['required']) { @($rel.required | Where-Object { $o.Relations -contains $_ }) } else { @() }
                    $doc.required = @(@($doc.required | Where-Object { $_ -ne 'relations' }) + $lifted)
                }
                $changed = $true
            }
            if ($changed) { & $writeJson $schemaPath $doc; Write-Output "schema flattened: $schemaRel" }
            if ($doc.PSObject.Properties['additionalProperties'] -and $doc.additionalProperties -ne $false -or -not $doc.PSObject.Properties['additionalProperties']) {
                Write-Warning "$Path`: schema '$schemaRel' must set additionalProperties: false"
            }
            if ($doc.properties -and -not $o.Entries.Contains('bind')) {
                foreach ($p in $doc.properties.PSObject.Properties.Name) {
                    # A create names its item: its label part binds, as a create always meant it to.
                    if ($o.Owner -match '(^|-)create$' -and $p -eq $labelPart) { continue }
                    if ($partsNow.Contains($p) -and -not $o.Written.Contains($p) -and -not $o.Binds.Contains($p)) { $unbind.Add($p) }
                }
            }
            foreach ($w in $o.Written) { if (-not ($doc.properties -and $doc.properties.PSObject.Properties[$w])) { Write-Warning "$Path`: '$w' is written by $($o.Owner) but its schema '$schemaRel' has no such property" } }
        }
        foreach ($p in $unbind) { $o.Binds[$p] = 'null' }
        foreach ($k in $o.Removed) { $o.Entries.Remove($k) }
        $o.AddBind = $o.Binds.Count -gt 0 -and -not $o.Entries.Contains('bind')
        if ($o.AddBind) { $o.Entries['bind'] = Flow-Text $o.Binds }
        if ($o.Inline) {
            $line = $lines[$o.Line]
            $lines[$o.Line] = $line.Substring(0, $o.Open) + (Flow-Text $o.Entries) + $line.Substring($o.Close + 1)
        }
        else {
            $pad = ' ' * $o.ChildIndent
            for ($j = $o.End - 1; $j -gt $o.Line; $j--) {
                if ($lines[$j] -match '^(\s*)([\w-]+):' -and $Matches[1].Length -eq $o.ChildIndent -and $Matches[2] -in $o.Removed) { $lines.RemoveAt($j) }
            }
            $at = $o.Line + 1
            if ($o.Generated) { $lines.Insert($at, "${pad}schema: $schemaRel"); $at++ }
            if ($o.AddBind) {
                while ($at -lt $lines.Count -and $lines[$at].Trim() -ne '' -and (Indent $lines[$at]) -ge $o.ChildIndent) { $at++ }
                $lines.Insert($at, "${pad}bind: $($o.Entries['bind'])")
            }
        }
    }
    if ($sawTitle) { $parts['title'] = $templates['title'] }
    foreach ($e in $sectionParts.GetEnumerator()) {
        $heading = if ($e.Value -match '^[\w][\w -]*$') { $e.Value } else { '"' + $e.Value.Trim('"') + '"' }
        $parts[$e.Key] = "{type: string, contentMediaType: text/plain, title: $heading}"
    }
    foreach ($kind in $linkKinds) { $parts[$kind] = "{type: array, items: {type: string}, aw-link: $kind}" }
    if ($linkKinds.Count -gt 0) { $parts['links'] = $templates['links'] }
}

# What the workflow does, without comments and without its own `parts:` block.
$existing = Find-Block 'parts'
$code = (0..($lines.Count - 1) | Where-Object { $null -eq $existing -or $_ -lt $existing.Start -or $_ -ge $existing.End } |
    ForEach-Object { $lines[$_] } | Where-Object { $_ -notmatch '^\s*#' }) -join "`n"

# 3. Writes the workflow makes, by usage.
$filesChildren = $code -match '(?m)^\s*(output:.*\bitems:|items:)' -or $code -match 'child-items'
if ($code -match 'title:\s*true' -or $filesChildren -or $code -match '(?m)^\s+create:') { $parts['title'] = $templates['title'] }
if ($code -match '\brelations:' -or $code -match '(?<![\w-])(link|unlink)(?![\w-])') { $parts['links'] = $templates['links'] }
if ($code -match '\b(add|remove|has|set)-tags?\b' -or $code -match '\btags:') { $parts['tags'] = $templates['tags'] }
if ($code -match '\bscope\b' -or $code -match '-scope\b') { $parts['scope'] = $templates['scope'] }
$usesCriteria = $hadCriteria -or $code -match '\bcriteri(a|on)\b'
if ($code -match 'child-items') { $parts['depends-on'] = $templates['depends-on'] }
foreach ($m in [regex]::Matches($code, 'set-field[^\n]*?\bname:\s*([A-Za-z][\w-]*)')) { if (-not $parts.Contains($m.Groups[1].Value)) { $parts[$m.Groups[1].Value] = $kinds['text'] } }

# 4. Child entries: every property an output schema lets a child carry, except the entry's own meta keys.
if ($filesChildren) {
    $dir = Split-Path -Parent $file
    foreach ($m in [regex]::Matches($code, '\bschema:\s*([^\s,}]+\.json)')) {
        foreach ($p in (Child-Properties (Join-Path $dir $m.Groups[1].Value))) {
            $name = $p.Name
            if ($name -in 'key', 'type', 'id', 'parent' -or $parts.Contains($name)) { continue }
            if ($name -eq 'sections') { Write-Warning "$Path`: child entries in '$($m.Groups[1].Value)' carry a sections map; give each section its own markdown part and schema property"; continue }
            if ($name -eq 'criteria') { $usesCriteria = $true; continue }
            if ($templates.Contains($name)) { $parts[$name] = $templates[$name]; continue }
            $t = if ($p.Schema -and $p.Schema.PSObject.Properties['type']) { $p.Schema.type } else { $null }
            $parts[$name] = switch ($t) {
                'array' { '{type: array, items: {type: string}, aw-link: ' + $name + '}' }
                'number' { '{type: number}' } 'integer' { '{type: integer}' } 'boolean' { '{type: boolean}' }
                'object' { '{type: object}' }
                default { '{type: string}' }
            }
            if ($t -eq 'array' -and $code -notmatch "(?m)^\s*-?\s*(name|inverse):\s*$([regex]::Escape($name))\s*$") { $parts[$name] = '{type: array, items: {type: string}}' }
        }
    }
}

# 5. Merge into `parts:` (existing entries win) and add `label: title`.
$partsBlock = Find-Block 'parts'
$declared = if ($null -ne $partsBlock) { (Block-Entries $partsBlock).Keys } else { @() }
$add = [Collections.Generic.List[string]]::new()
foreach ($e in $parts.GetEnumerator()) { if ($e.Key -notin $declared) { $add.Add("  $($e.Key): $($e.Value)") } }
if ($usesCriteria -and 'criteria' -notin $declared) { $add.AddRange([string[]]$criteriaPart) }

if ($add.Count -gt 0) {
    if ($null -ne $partsBlock) { $lines.InsertRange($partsBlock.End, $add) }
    else {
        $types = Find-Block 'types'
        $at = if ($null -ne $types) { $types.Start } else { $lines.Count }
        # Keep a comment that heads `types:` attached to it.
        while ($at -gt 0 -and $lines[$at - 1] -match '^#') { $at-- }
        $insert = [Collections.Generic.List[string]]::new()
        $insert.Add('parts:')
        $insert.AddRange($add)
        $insert.Add('')
        $lines.InsertRange($at, $insert)
    }
}
if ($parts.Contains('title') -or 'title' -in $declared) {
    if ($null -eq (Find-Block 'label')) {
        $p = Find-Block 'parts'
        $lines.Insert($p.Start, 'label: title')
    }
}

# 6. Generic part keys and commands.
#    `facets: {p: {min, max}}` -> `holds: [{schema: {required: [p], properties: {p: {minItems, maxItems}}}}]`
#    output `items: [t...]` -> `children: {items: {types: [t...]}}`
#    output `feedback: f` (+ `criteria-of: o`) -> `review: {covers: criteria, of: o, findings: f}` (covers only with a criteria part)
#    `file-scope: true` -> `file-scope: scope`
#    set-scope, has-section, set-section, has-tag, add-tag, add-criterion, has-criteria -> part-has / part-add / part-set
function Parent-Key([int]$at) {
    $ind = Indent $lines[$at]
    for ($i = $at - 1; $i -ge 0; $i--) {
        if ($lines[$i].Trim() -eq '' -or $lines[$i] -match '^\s*#') { continue }
        if ((Indent $lines[$i]) -lt $ind -and $lines[$i] -match '^\s*-?\s*([\w-]+):') { return $Matches[1] }
    }
    return $null
}
function Rewrite-Command([string]$cmd, $with) {
    $w = [ordered]@{}
    switch ($cmd) {
        'set-scope' { $w['part'] = 'scope'; $w['value'] = $with['globs']; return @('part-set', $w) }
        'has-tag' { $w['part'] = 'tags'; $w['value'] = $with['tag']; return @('part-has', $w) }
        'add-tag' { $w['part'] = 'tags'; $w['value'] = $with['tag']; return @('part-add', $w) }
        'add-criterion' { $w['part'] = 'criteria'; $w['value'] = $with['text']; return @('part-add', $w) }
        'has-criteria' { $w['part'] = 'criteria'; return @('part-has', $w) }
        'has-section' { $w['part'] = (Section-Part $with['name']); return @('part-has', $w) }
        'set-section' { $w['part'] = (Section-Part $with['name']); $w['value'] = $with['text']; return @('part-set', $w) }
    }
    return $null
}
$partsNowBlock = Find-Block 'parts'
$partNames = if ($null -ne $partsNowBlock) { @((Block-Entries $partsNowBlock).Keys) } else { @() }
$headings = @{}
if ($null -ne $partsNowBlock) {
    for ($j = $partsNowBlock.Start; $j -lt $partsNowBlock.End; $j++) {
        if ($lines[$j] -match '^  ([\w-]+):\s*\{.*contentMediaType:\s*text/(?:markdown|plain).*\btitle:\s*"?([^",}]+?)"?\s*[,}]') { $headings[$Matches[2]] = $Matches[1] }
        elseif ($lines[$j] -match '^  ([\w-]+):\s*$') { $blockPart = $Matches[1] }
        elseif ($null -ne $blockPart -and $lines[$j] -match '^    title:\s*"?([^"#]+?)"?\s*$') { $headings[$Matches[1]] = $blockPart }
    }
}
# A context entry: a part name stays, a heading becomes the part it titles.
function Context-Names([string]$text) {
    $names = if ($text.TrimStart().StartsWith('[')) { List-Items $text } else { @($text.Trim()) }
    $mapped = foreach ($n in $names) { $h = $n.Trim('"', "'"); if ($h -cin $partNames) { $h } elseif ($headings.ContainsKey($h)) { $headings[$h] } else { Write-Warning "$Path`: context entry '$h' names no part; convert by hand"; $h } }
    return '[' + (@($mapped) -join ', ') + ']'
}
function Section-Part([string]$heading) {
    $h = $heading.Trim('"', "'")
    if ($headings.ContainsKey($h)) { return $headings[$h] }
    return ($h.ToLowerInvariant() -replace '[^a-z0-9]+', '-').Trim('-')
}
$covers = if ('criteria' -in $partNames) { 'covers: criteria, ' } else { '' }
for ($i = $lines.Count - 1; $i -ge 0; $i--) {
    $line = $lines[$i]
    if ($line -match '^\s*#') { continue }
    if ($line -match '^(\s*)file-scope:\s*true\b(.*)$') { $lines[$i] = "$($Matches[1])file-scope: scope$($Matches[2])"; continue }
    # Output children: inline in an `output: {...}` or a block key under `output:`.
    $childRx = '(?<![\w-])items:\s*(?:\[([\w-]+(?:\s*,\s*[\w-]+)*)\]|([A-Za-z][\w-]*)(?=\s*[,}]|\s*$))'
    if (($line -match '\boutput:\s*\{' -or (Parent-Key $i) -eq 'output') -and $line -match $childRx) {
        $line = [regex]::Replace($line, $childRx, { param($m) $t = if ($m.Groups[1].Success) { $m.Groups[1].Value } else { $m.Groups[2].Value }; "children: {items: {types: [$t]}}" })
        $lines[$i] = $line
    }
    # Review, inline.
    $m = [regex]::Match($line, '\boutput:\s*\{')
    if ($m.Success -and $line -match '\b(feedback|criteria-of):') {
        $open = $m.Index + $m.Length - 1; $close = Brace-End $line $open
        $e = Flow-Entries $line.Substring($open + 1, $close - $open - 1)
        $of = if ($e.Contains('criteria-of')) { "of: $($e['criteria-of']), " } else { '' }
        $review = "{$covers${of}findings: $($e['feedback'])}"
        $e.Remove('criteria-of'); $e.Remove('feedback'); $e['review'] = $review
        $lines[$i] = $line.Substring(0, $open) + (Flow-Text $e) + $line.Substring($close + 1)
        continue
    }
    # Review, block: `feedback:` with an optional sibling `criteria-of:`.
    if ($line -match '^(\s*)feedback:\s*(.+?)\s*$' -and (Parent-Key $i) -eq 'output') {
        $pad = $Matches[1]; $findings = $Matches[2]; $of = ''
        for ($j = $i - 1; $j -ge 0 -and (Indent $lines[$j]) -ge $pad.Length; $j--) {
            if ($lines[$j] -match "^$pad" + 'criteria-of:\s*(\S+)') { $of = "of: $($Matches[1]), "; $lines.RemoveAt($j); $i--; break }
        }
        for ($j = $i + 1; $j -lt $lines.Count -and (Indent $lines[$j]) -ge $pad.Length -and $lines[$j].Trim() -ne ''; $j++) {
            if ($lines[$j] -match "^$pad" + 'criteria-of:\s*(\S+)') { $of = "of: $($Matches[1]), "; $lines.RemoveAt($j); break }
        }
        $lines[$i] = "${pad}review: {$covers${of}findings: $findings}"
        continue
    }
    # Type `facets:` block -> `holds:`.
    if ($line -match '^(\s*)facets:\s*$') {
        $pad = $Matches[1]
        $end = $i + 1
        while ($end -lt $lines.Count -and ($lines[$end].Trim() -eq '' -or (Indent $lines[$end]) -gt $pad.Length)) { $end++ }
        $req = [Collections.Generic.List[string]]::new(); $props = [Collections.Generic.List[string]]::new()
        for ($j = $i + 1; $j -lt $end; $j++) {
            if ($lines[$j] -notmatch '^\s*([\w-]+):\s*\{(.*)\}\s*$') { if ($lines[$j].Trim() -ne '') { Write-Warning "$Path`: facet line '$($lines[$j].Trim())' needs converting by hand" }; continue }
            $name = $Matches[1]; $fe = Flow-Entries $Matches[2]; $kw = [Collections.Generic.List[string]]::new()
            foreach ($k in $fe.Keys) {
                switch ($k) {
                    'min' { $kw.Add("minItems: $($fe[$k])") }
                    'max' { $kw.Add("maxItems: $($fe[$k])") }
                    default { Write-Warning "$Path`: facet '$name.$k' needs converting by hand" }
                }
            }
            $req.Add($name); $props.Add("${name}: {$($kw -join ', ')}")
        }
        $lines.RemoveRange($i, $end - $i)
        $lines.InsertRange($i, [string[]]@("${pad}holds:", "$pad  - schema: {required: [$($req -join ', ')], properties: {$($props -join ', ')}}"))
        continue
    }
    # State context, inline: `sections` -> `parts`, headings -> part names.
    $cx = [regex]::Match($line, '\bcontext:\s*\{')
    if ($cx.Success -and $line -match '\b(sections|parent):') {
        $open = $cx.Index + $cx.Length - 1; $close = Brace-End $line $open
        $e = Flow-Entries $line.Substring($open + 1, $close - $open - 1)
        $n = [ordered]@{}
        foreach ($k in $e.Keys) {
            switch ($k) {
                'sections' { $n['parts'] = Context-Names $e[$k] }
                'parent' { $n['parent'] = Context-Names $e[$k] }
                default { $n[$k] = $e[$k] }
            }
        }
        $lines[$i] = $line.Substring(0, $open) + (Flow-Text $n) + $line.Substring($close + 1)
        continue
    }
    if ($line -match '\bfacet:') { Write-Warning "$Path`: guard 'facet:' at line $($i + 1) becomes 'holds: {<part>: <schema>}'; convert by hand" }
    # Commands: `{command: c, with: {...}}`, one line.
    $cm = [regex]::Match($line, '\{\s*command:\s*([\w-]+)\s*(?:,\s*with:\s*\{([^{}]*)\})?\s*\}')
    if ($cm.Success) {
        $with = Flow-Entries $cm.Groups[2].Value
        $new = Rewrite-Command $cm.Groups[1].Value $with
        if ($null -ne $new) {
            $text2 = "{command: $($new[0]), with: $(Flow-Text $new[1])}"
            $lines[$i] = $line.Substring(0, $cm.Index) + $text2 + $line.Substring($cm.Index + $cm.Length)
        }
        elseif ($cm.Groups[1].Value -eq 'remove-tag') { Write-Warning "$Path`: remove-tag at line $($i + 1) has no generic command; write the part with a move schema" }
    }
}

$out = ($lines -join $newline)
if ($out -ne $text) {
    [IO.File]::WriteAllText($file, $out, [Text.UTF8Encoding]::new($false))
    Write-Output "converted: $Path"
}
