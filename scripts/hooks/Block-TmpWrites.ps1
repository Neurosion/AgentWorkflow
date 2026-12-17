# PreToolUse guard: agent scratch belongs in the claim's worktree (<worktree>/.scratch/, git-ignored),
# never in system temp, where it outlives the work and piles up. Reads stay allowed; only writes and temp creators are denied.
# Fails closed on bad input: any error blocks the call (exit 2).
$ErrorActionPreference = 'Stop'
try {
    $payload = [Console]::In.ReadToEnd() | ConvertFrom-Json
    if ($null -eq $payload -or $null -eq $payload.tool_input) { throw 'payload has no tool_input' }
    $tool = [string]$payload.tool_name

    # Whole-segment match: `tmp` must follow the root, so .scratch/tmp, src/tmpl and tmp2 pass.
    $systemTemp = [IO.Path]::GetTempPath().TrimEnd('\', '/')
    $tempValue = (@($systemTemp, ($systemTemp -replace '\\', '/')) | ForEach-Object { [regex]::Escape($_) }) -join '|'
    $tmpPath = '(?i)(?:(?<![\w.-])(?:[a-z]:[\\/]+tmp|/c/tmp|/var/tmp|/tmp)(?=[\\/"''\s]|$)' +
        '|AppData[\\/]+Local[\\/]+Temp' +
        '|\$env:(?:TEMP|TMP)\b|\$\{env:(?:TEMP|TMP)\}|%(?:TEMP|TMP)%|\$\{?(?:TEMP|TMP|TMPDIR)\b|GetTempPath\s*\(' +
        "|(?<![\w.-])(?:$tempValue)(?=[\\/`"'\s]|`$))"

    # Shell forms that create or change files, or move the working directory into temp.
    # tar writes by mode: a single-dash cluster or long option inside a tar segment, or an old-style first bundle.
    # Short letters are case-sensitive: -C (directory) and -X (exclude-from) are not modes.
    # tar must be the command word (tar, tar.exe, gtar, bsdtar), not a `.tar` file extension. Long modes match unambiguous prefixes (--extr, --cre).
    $tarWord = '(?<![\w.-])(?:g|bsd)?tar(?:\.exe)?\b'
    $tarMode = $tarWord + '[^|;&\r\n]*?(?:(?<!\S)-(?!-)(?-i:[A-Za-z]*[xcru])|(?<!\S)--(?:ext|cr|ap|up|ge)[a-z]*\b)|' + $tarWord + '\s+(?-i:[A-Za-z]*[xcru][A-Za-z]*)(?=\s|$)'
    $writeVerb = "(?i)(?:>>?|<<|\btee\b|\bcp\b|\bmv\b|\bmkdir\b|\btouch\b|\bunzip\b|$tarMode|" + '\bExport-Csv\b|\bExport-Clixml\b|\bCompress-Archive\b|' +
        '\bgit\b[^|;&]*\b(?:clone|worktree\s+add)\b|--output\b|(?<!\S)-o(?=\s)|(?<!\S)-Out(?:File|putPath)\b|\bNew-Item\b|\bSet-Content\b|\bAdd-Content\b|\bOut-File\b|\bCopy-Item\b|\bMove-Item\b|\bExpand-Archive\b|\bdotnet\s+new\b|\[(?:System\.)?IO\.(?:File|Directory)\]::(?:Write|Append|Create|Copy|Move|Open)|\bpython3?\b|\bnode\b)'
    # Moving the working directory into temp: judged per segment, so `ls /tmp; cd src` passes.
    $dirChange = '(?i)\b(?:cd|Set-Location|Push-Location)\b'

    # Descriptor redirects (2>&1, 2>/dev/null, 2>$null, &>/dev/null) write nothing.
    $fdRedirect = '(?i)(?:\d|&)?>>?\s*(?:&\d-?|/dev/null\b|\$null\b)'
    # grep/rg -o means only-matching, not output file.
    $grepSegment = '(?i)^\s*(?:git\s+)?(?:grep|rg|egrep|fgrep)\b'

    # Creators are refused only as calls: a command-position word, an assignment value or a .NET member call.
    # Words in arguments (git log --grep=mktemp, git grep mktemp) and quoted text are mentions.
    $callStart = '(?:^|[|;&(`\r\n]|\$\(|(?<![-\w])\$?[A-Za-z_]\w*\s*=)\s*(?:(?:sudo|command|exec|env)\s+)?'
    $creatorCall = "(?im)$callStart(?:mktemp|New-TemporaryFile)\b|\[(?:System\.)?IO\.Path\]::GetTempFileName\s*\("

    function Remove-Quoted([string]$text) {
        $noSingle = [regex]::Replace($text, "'[^']*'", '')
        # Keep $(...) inside double quotes: it runs.
        [regex]::Replace($noSingle, '"([^"]*)"', {
                param($m)
                ([regex]::Matches($m.Groups[1].Value, '\$\([^)]*\)') | ForEach-Object { $_.Value }) -join ' '
            })
    }

    $blocked = switch -Regex ($tool) {
        '^(Write|Edit|NotebookEdit)$' { [string]$payload.tool_input.file_path -match $tmpPath }
        '^(Bash|PowerShell)$' {
            $command = [string]$payload.tool_input.command
            $writeText = [regex]::Replace($command, $fdRedirect, ' ')
            $writeText = [regex]::Replace($writeText, '[^|;&\r\n]+', {
                    param($m)
                    if ($m.Value -match $grepSegment) { $m.Value -replace '(?<!\S)-o(?=\s|$)', '' } else { $m.Value }
                })
            $changesDirToTemp = @([regex]::Matches($writeText, '[^|;&\r\n]+') | Where-Object { $_.Value -match $dirChange -and $_.Value -match $tmpPath }).Count -gt 0
            $writesTemp = (($command -match $tmpPath) -and ($writeText -match $writeVerb)) -or $changesDirToTemp
            $createsTemp = (Remove-Quoted $command) -match $creatorCall
            $writesTemp -or $createsTemp
        }
        default { $false }
    }
    if (-not $blocked) { exit 0 }

    @{
        hookSpecificOutput = @{
            hookEventName            = 'PreToolUse'
            permissionDecision       = 'deny'
            permissionDecisionReason = 'Blocked write to system temp. Put scratch files in your worktree''s .scratch/ folder (git-ignored, removed with the worktree), and review checkouts in agents/worktrees/rv-<item-id>. Reading temp is allowed.'
        }
    } | ConvertTo-Json -Compress
    exit 0
}
catch {
    [Console]::Error.WriteLine("Tmp-write guard failed, blocking: $_")
    exit 2
}
