using System.Diagnostics;
using System.Text.Json.Nodes;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Tooling;

// Runs scripts/hooks/Block-TmpWrites.ps1 as Claude Code does: PreToolUse JSON on stdin.
public class TmpWriteHookTests
{
    private static readonly string Script = Path.Combine(SourceTree.Root, "scripts", "hooks", "Block-TmpWrites.ps1");

    public static TheoryData<string, string> TempFilePaths() => new()
    {
        { "Write", @"C:\tmp\x" },
        { "Write", "D:/tmp/x" },
        { "Edit", "/tmp/x" },
        { "NotebookEdit", "/c/tmp/x" },
        { "Write", Path.Combine(RuntimeTemp, "x") },
        { "Write", Path.Combine(RuntimeTemp, "x").Replace('\\', '/') },
        { "Edit", "/c/Users/user/AppData/Local/Temp/x" },
        { "Write", @"C:\Users\user\AppData\Local\Temp\x" },
        { "Write", @"c:\USERS\user\appdata\local\TEMP\x" },
        { "Write", @"C:\TMP\x" },
        { "Write", "/Tmp/x" },
        { "Write", "/var/tmp/x" },
        { "Write", @"\\?\D:\tmp\x" },
        { "Write", "//?/D:/tmp/x" },
        { "Write", @"\\?\" + Path.Combine(RuntimeTemp, "x") },
    };

    public static TheoryData<string> WriteCommands() => new()
    {
        "echo hi > /tmp/x",
        @"echo hi >> C:\tmp\x",
        @"Set-Content $env:TEMP\x hi",
        "Out-File $env:TMP/x",
        @"echo hi > %TEMP%\x",
        "cp a $TMPDIR/x",
        "cp a ${TMPDIR:-/tmp}/x",
        "cd /tmp",
        "Set-Location $env:TEMP",
        @"Push-Location C:\tmp",
        "cat <<EOF > /tmp/x",
        "python -c \"open('/tmp/x','w').write('a')\"",
        "node -e \"require('fs').writeFileSync('/tmp/x','a')\"",
        "dotnet build 2>&1 > /tmp/x",
        "curl -o /tmp/x http://h",
        @"Invoke-WebRequest https://h -OutFile $env:TEMP\x",
        "[IO.File]::WriteAllText(\"$env:TEMP\\x\", 'a')",
        "Set-Content (Join-Path ([IO.Path]::GetTempPath()) x) hi",
        @"Set-Content ${env:TEMP}\x hi",
        "tar -xf a.tar -C /tmp",
        "tar --extract -f a.tar -C $env:TEMP",
        "tar --extract -f a.tar --directory=$env:TEMP",
        "tar --extract -f a.tar --directory $env:TEMP",
        "tar --create -f a.tar src -C $env:TEMP",
        "tar --create -f a.tar src --directory=" + RuntimeTemp.Replace('\\', '/'),
        @"tar --create -f a.tar src --directory C:\Users\user\AppData\Local\Temp",
        "tar --append -f a.tar b -C $env:TEMP",
        "tar --update -f a.tar b -C $env:TEMP",
        "tar --create --file=$env:TEMP/a.tar src",
        @"Get-Process | Export-Csv $env:TEMP\x.csv",
        @"Get-Process | Export-Csv -Path $env:TEMP\x.csv",
        @"Get-Process | export-csv -LiteralPath $env:TEMP\x.csv",
        @"Get-Process | Export-Clixml $env:TEMP\x.xml",
        @"Get-Process | Export-Clixml -Path " + Path.Combine(RuntimeTemp, "x.xml"),
        @"Compress-Archive -Path src -DestinationPath $env:TEMP\x.zip",
        @"Compress-Archive src $env:TEMP\x.zip",
        "tar -xzf a.tar -C $env:TEMP",
        "tar -cvf $env:TEMP/a.tar src",
        "tar -rf $env:TEMP/a.tar b",
        "tar xf a.tar -C $env:TEMP",
        "tar --get -f a.tar -C $env:TEMP",
        "tar -f a.tar --extract --directory=$env:TEMP",
        "tar -C $env:TEMP -xf a.tar",
        "tar --create -f a.tar src -C \"$env:TEMP\"",
        "tar --extr -f a.tar -C $env:TEMP",
        "tar --ext -f a.tar -C $env:TEMP",
        "tar --cre -f a.tar src -C $env:TEMP",
        "tar --app -f a.tar b -C $env:TEMP",
        "tar --upd -f a.tar b -C $env:TEMP",
        "tar --ge -f a.tar -C $env:TEMP",
        "tar.exe xf a.tar -C $env:TEMP",
        "tar.exe -xf a.tar -C $env:TEMP",
        "gtar -xf a.tar -C $env:TEMP",
        "bsdtar -xf a.tar -C $env:TEMP",
        "/usr/bin/tar -xf a.tar -C /tmp",
        // Known limit (TD risks): the whole-command temp match also refuses a temp read that writes into the worktree.
        "tar -xf $env:TEMP/a.tar -C .scratch/x",
    };

    public static TheoryData<string> TarListings() => new()
    {
        "tar -C $env:TEMP -tf a.tar",
        "tar -tf a.tar -C $env:TEMP",
        "tar -tf a.tar --directory=$env:TEMP",
        "tar -t --exclude=x -f $env:TEMP/a.tar",
        "tar -tX skip.txt -f a.tar -C $env:TEMP",
        "tar -tf a.tar; ls $env:TEMP",
        "find /tmp -name '*.tar' -print",
        "find /tmp -name \"*.tar\" -exec ls -l {} +",
        "Get-ChildItem $env:TEMP -Include *.tar -Name -Recurse",
        "tar.exe -tf a.tar -C $env:TEMP",
        "tar --exclude=x -tf $env:TEMP/a.tar",
    };

    public static TheoryData<string> WorktreeTargets() => new()
    {
        "tar --extract -f a.tar -C .scratch/x",
        "tar --extract -f a.tar --directory=.scratch/x",
        "tar --extract -f a.tar --directory .scratch/x",
        "tar --create -f a.tar src -C .scratch/x",
        "tar --create -f a.tar src --directory=.scratch/x",
        "tar --create -f a.tar src --directory .scratch/x",
        "tar --append -f a.tar b -C .scratch/x",
        "tar --update -f a.tar b -C .scratch/x",
        "tar --create --file=.scratch/x/a.tar src",
        "Get-Process | Export-Csv .scratch/x/x.csv",
        "Get-Process | Export-Clixml .scratch/x/x.xml",
        "Compress-Archive -Path src -DestinationPath .scratch/x/x.zip",
    };

    private static string RuntimeTemp => Path.GetTempPath();

    public static TheoryData<string> CreatorCalls() => new()
    {
        "mktemp",
        "mktemp -d",
        "x=$(mktemp)",
        "ls; New-TemporaryFile",
        "$f = [IO.Path]::GetTempFileName()",
        "$f = [System.IO.Path]::GetTempFileName()",
        "echo a | mktemp",
        "x=\"$(mktemp -d)\"",
    };

    public static TheoryData<string> ReadsWithFdRedirects() => new()
    {
        "tail -n 5 /tmp/x 2>/dev/null",
        @"Get-Content $env:TEMP\x 2>$null",
        @"cat C:\tmp\x 2>&1 | Select-String y",
        "ls /c/Users/user/AppData/Local/Temp 2>&1",
        "grep a /tmp/x &>/dev/null",
        "ls /tmp; cd src",
        "tar -tf /tmp/x.tar",
    };

    public static TheoryData<string> OnlyMatchingFlag() => new()
    {
        "grep -o pat /tmp/x",
        @"rg -o pat $env:TEMP\x",
        "git grep -o pat /tmp/x",
    };

    public static TheoryData<string, string, string> CreatorMentions() => new()
    {
        { "Bash", "command", "git grep GetTempFileName" },
        { "Bash", "command", "rg New-TemporaryFile src" },
        { "Bash", "command", "git log --grep mktemp" },
        { "Bash", "command", "git log --grep=mktemp" },
        { "PowerShell", "command", "git log --grep=New-TemporaryFile" },
        { "Bash", "command", "git commit -m \"drop mktemp use\"" },
        { "PowerShell", "command", "git commit -m \"[IO.Path]::GetTempFileName() gone\"" },
        { "Bash", "command", "echo 'mktemp'" },
        { "Grep", "pattern", "GetTempFileName" },
    };

    public static TheoryData<string, string, string> PlainReads() => new()
    {
        { "Read", "file_path", @"C:\Users\user\AppData\Local\Temp\claude\out.txt" },
        { "Bash", "command", "cat /tmp/x" },
        { "PowerShell", "command", @"Get-Content $env:TEMP\x" },
        { "PowerShell", "command", "ls $env:TEMP" },
        { "Bash", "command", "tail -n 20 /c/tmp/x" },
    };

    public static TheoryData<string, string> ToolingCommands() => new()
    {
        { "Bash", "dotnet test --no-build" },
        { "PowerShell", "dotnet build -m:1" },
        { "Bash", "aw hook post-tool-use" },
    };

    public static TheoryData<string, string> LookAlikes() => new()
    {
        { "Write", ".scratch/tmp/x" },
        { "Write", "src/tmpl/x" },
        { "Write", @"C:\repo\tmp2\x" },
        { "Write", "/temporary/x" },
        { "Write", @"C:\repo\tmp\x" },
    };

    public static TheoryData<string> BadInput() => new()
    {
        "",
        "not json",
        "{\"tool_name\":\"Write\"}",
    };

    [Theory]
    [MemberData(nameof(TempFilePaths))]
    public void File_tools_writing_under_system_temp_are_denied(string tool, string path)
    {
        var run = RunHook(Payload(tool, "file_path", path));

        run.ExitCode.ShouldBe(0, run.StdErr);
        Denied(run).ShouldBeTrue(run.StdOut);
    }

    [Theory]
    [MemberData(nameof(WriteCommands))]
    public void Shell_commands_naming_temp_with_a_write_form_are_denied(string command)
    {
        var bash = RunHook(Payload("Bash", "command", command));
        var pwsh = RunHook(Payload("PowerShell", "command", command));

        var result = new[] { Denied(bash), Denied(pwsh) };

        result.ShouldBe([true, true], $"{command}: {bash.StdOut}{bash.StdErr}");
    }

    [Theory]
    [MemberData(nameof(CreatorCalls))]
    public void Temp_creators_called_directly_are_denied(string command)
    {
        var run = RunHook(Payload("PowerShell", "command", command));

        run.ExitCode.ShouldBe(0, run.StdErr);
        Denied(run).ShouldBeTrue(run.StdOut);
    }

    [Fact]
    public void The_deny_reason_names_the_scratch_folder_and_the_review_checkout_place()
    {
        var run = RunHook(Payload("Write", "file_path", "/tmp/x"));

        var reason = JsonNode.Parse(run.StdOut)!["hookSpecificOutput"]!["permissionDecisionReason"]!.GetValue<string>();

        reason.ShouldContain(".scratch/");
        reason.ShouldContain("agents/worktrees/rv-<item-id>");
    }

    [Theory]
    [MemberData(nameof(ReadsWithFdRedirects))]
    public void Reads_of_temp_with_descriptor_redirects_are_allowed(string command)
    {
        var run = RunHook(Payload("Bash", "command", command));

        AssertAllowed(run);
    }

    [Theory]
    [MemberData(nameof(TarListings))]
    public void Tar_listings_are_allowed_whatever_the_directory_flag_names(string command)
    {
        var run = RunHook(Payload("Bash", "command", command));

        AssertAllowed(run);
    }

    [Theory]
    [MemberData(nameof(WorktreeTargets))]
    public void Writes_aimed_at_the_worktree_are_allowed(string command)
    {
        var bash = RunHook(Payload("Bash", "command", command));
        var pwsh = RunHook(Payload("PowerShell", "command", command));

        AssertAllowed(bash);
        AssertAllowed(pwsh);
    }

    [Theory]
    [MemberData(nameof(OnlyMatchingFlag))]
    public void Grep_only_matching_flag_is_not_an_output_file(string command)
    {
        var run = RunHook(Payload("Bash", "command", command));

        AssertAllowed(run);
    }

    [Theory]
    [MemberData(nameof(CreatorMentions))]
    public void Temp_creators_mentioned_but_not_called_are_allowed(string tool, string key, string text)
    {
        var run = RunHook(Payload(tool, key, text));

        AssertAllowed(run);
    }

    [Theory]
    [MemberData(nameof(PlainReads))]
    public void Plain_reads_of_temp_are_allowed(string tool, string key, string text)
    {
        var run = RunHook(Payload(tool, key, text));

        AssertAllowed(run);
    }

    [Theory]
    [MemberData(nameof(ToolingCommands))]
    public void Tooling_commands_that_do_not_name_temp_are_allowed(string tool, string command)
    {
        var run = RunHook(Payload(tool, "command", command));

        AssertAllowed(run);
    }

    [Theory]
    [MemberData(nameof(LookAlikes))]
    public void Paths_that_only_resemble_temp_are_allowed(string tool, string path)
    {
        var run = RunHook(Payload(tool, "file_path", path));

        AssertAllowed(run);
    }

    [Theory]
    [MemberData(nameof(BadInput))]
    public void Input_that_is_not_a_tool_call_blocks_with_exit_2(string stdin)
    {
        var run = RunHook(stdin);

        var result = (run.ExitCode, run.StdErr.Length > 0, run.StdOut);

        result.ShouldBe((2, true, ""));
    }

    [Fact]
    public void Without_CLAUDE_PROJECT_DIR_the_settings_command_does_not_run_the_guard()
    {
        var settings = JsonNode.Parse(File.ReadAllText(Path.Combine(SourceTree.Root, ".claude", "settings.json")))!;
        var command = settings["hooks"]!["PreToolUse"]![0]!["hooks"]![0]!["command"]!.GetValue<string>();
        var payload = Payload("Write", "file_path", "/tmp/x");

        var run = Run("pwsh", ["-NoProfile", "-Command", command], payload, removeEnv: "CLAUDE_PROJECT_DIR");

        Denied(run).ShouldBeFalse(run.StdOut);
        run.ExitCode.ShouldNotBe(2, "exit 2 would block every tool call when the variable is unset");
        run.ExitCode.ShouldNotBe(0, "the script must not have been found and run");
    }

    [Fact]
    public void Settings_run_the_repo_guard_for_every_write_capable_tool_in_one_entry()
    {
        var settings = JsonNode.Parse(File.ReadAllText(Path.Combine(SourceTree.Root, ".claude", "settings.json")))!;

        var entries = settings["hooks"]!["PreToolUse"]!.AsArray();
        var entry = entries.Single()!;
        var hook = entry["hooks"]!.AsArray().Single()!;
        var result = (
            entry["matcher"]!.GetValue<string>(),
            hook["command"]!.GetValue<string>(),
            hook["shell"]!.GetValue<string>());

        result.ShouldBe((
            "Write|Edit|NotebookEdit|Bash|PowerShell",
            "pwsh -NoProfile -File \"$env:CLAUDE_PROJECT_DIR/scripts/hooks/Block-TmpWrites.ps1\"",
            "powershell"));
    }

    private static string Payload(string tool, string key, string value)
    {
        var input = new JsonObject { [key] = value };
        var payload = new JsonObject { ["tool_name"] = tool, ["tool_input"] = input };
        var result = payload.ToJsonString();
        return result;
    }

    private static void AssertAllowed(HookRun run)
    {
        var result = (run.ExitCode, run.StdOut, run.StdErr);

        result.ShouldBe((0, "", ""));
    }

    private static bool Denied(HookRun run) =>
        run.StdOut.Contains("\"permissionDecision\":\"deny\"", StringComparison.Ordinal);

    private static HookRun RunHook(string stdin) =>
        Run("pwsh", ["-NoProfile", "-File", Script], stdin, removeEnv: null);

    private static HookRun Run(string exe, string[] args, string stdin, string? removeEnv)
    {
        var info = new ProcessStartInfo(exe)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        if (removeEnv is not null)
        {
            info.Environment.Remove(removeEnv);
        }

        using var process = Process.Start(info)!;
        process.StandardInput.Write(stdin);
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        var result = new HookRun(process.ExitCode, stdout.Result, stderr.Result);
        return result;
    }

    private sealed record HookRun(int ExitCode, string StdOut, string StdErr);
}
