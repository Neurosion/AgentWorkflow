using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Cli;
using AgentWorkflow.Application.Hooks;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

// The file-scope hook command run by the shell Claude Code uses (Git Bash on Windows, sh elsewhere): only exit 0 lets the edit through, everything else is exit 2 with a reason.
public sealed class ScopeHookTests : IDisposable
{
    private const string OldSample = "Store__Kind=\"$STORE_KIND\" aw hook pre-tool-use --role \"$AGENT_ROLE\" --actor \"$AGENT_ACTOR\"";
    private const string NotFound = "File scope blocked the edit (fail closed): aw not found in the hook shell (looked for aw, aw.cmd)";
    private const string EndedWith = "File scope blocked the edit (fail closed): aw hook pre-tool-use ended with exit ";

    // The only folder on the shell's PATH, and its working directory.
    private readonly string _bin = Directory.CreateTempSubdirectory("aw-hook-bin").FullName;

    // The name `dotnet tool install` leaves on this OS.
    private static string Installed => OperatingSystem.IsWindows() ? "aw.cmd" : "aw";

    public void Dispose() => Directory.Delete(_bin, recursive: true);

    [Fact]
    public void Command_resolves_aw_then_aw_cmd_and_fails_closed_on_both_branches()
    {
        var block = $"exit {PreToolUseHook.Block}";

        ScopeHook.Command.ShouldBe(
            $"aw_bin=$(command -v aw || command -v aw.cmd) || {{ echo \"{NotFound}\" >&2; {block}; }}; "
            + "\"$aw_bin\" hook pre-tool-use --role \"$AGENT_ROLE\" --actor \"$AGENT_ACTOR\""
            + $" || {{ echo \"{EndedWith}$?\" >&2; {block}; }}");
        ScopeHook.ShellNames.ShouldBe(["aw", "aw.cmd"]);
    }

    [Fact]
    public void Hook_shell_runs_aw_cmd_and_passes_its_block_through()
    {
        Stub(Installed, exit: 2, error: "scope: out of scope");

        var (exit, error) = Run(ScopeHook.Command);

        exit.ShouldBe(2);
        error.ShouldContain("scope: out of scope");
    }

    [Fact]
    public void No_aw_in_hook_shell_blocks_with_reason()
    {
        var (exit, error) = Run(ScopeHook.Command);

        exit.ShouldBe(2);
        error.Trim().ShouldBe(NotFound);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(127)]
    [InlineData(255)]
    public void Non_zero_aw_exit_blocks_with_its_code(int code)
    {
        Stub(Installed, code);

        var (exit, error) = Run(ScopeHook.Command);

        exit.ShouldBe(2);
        error.Trim().ShouldBe(EndedWith + code);
    }

    [Fact]
    public void Aw_exit_2_keeps_aws_own_reason()
    {
        Stub(Installed, exit: 2, error: "reason-x");

        var (exit, error) = Run(ScopeHook.Command);

        exit.ShouldBe(2);
        error.ShouldContain("reason-x");
    }

    [Fact]
    public void Explicit_allow_passes()
    {
        Stub(Installed, exit: 0);

        var (exit, error) = Run(ScopeHook.Command);

        exit.ShouldBe(0);
        error.ShouldBeEmpty();
    }

    [Fact]
    public void Env_prefix_and_args_reach_aw()
    {
        if (OperatingSystem.IsWindows())
        {
            Write("aw.cmd", "@echo off\r\n>out.txt echo %Store__Kind%\r\n" + string.Concat(Enumerable.Range(1, 6).Select(i => $">>out.txt echo %~{i}\r\n")) + ">>out.txt echo [%~7]\r\n@exit /b 0\r\n");
        }
        else
        {
            Write("aw", "#!/bin/sh\nprintf '%s\\n' \"$Store__Kind\" \"$1\" \"$2\" \"$3\" \"$4\" \"$5\" \"$6\" \"[$7]\" > out.txt\n");
        }

        var command = ScopeHook.Command.Replace("\"$aw_bin\"", "Store__Kind=\"$STORE_KIND\" \"$aw_bin\"");

        var (exit, error) = Run(command, new() { ["STORE_KIND"] = "file", ["AGENT_ROLE"] = "dev", ["AGENT_ACTOR"] = "a 1" });

        exit.ShouldBe(0, error);
        File.ReadAllLines(Path.Combine(_bin, "out.txt")).ShouldBe(["file", "hook", "pre-tool-use", "--role", "dev", "--actor", "a 1", "[]"]);
    }

    [Fact]
    public void Aw_preferred_over_aw_cmd_when_both_present()
    {
        Write("aw", "#!/bin/sh\nexit 0\n");
        Write("aw.cmd", OperatingSystem.IsWindows() ? "@exit /b 2\r\n" : "#!/bin/sh\nexit 2\n");

        var (exit, error) = Run(ScopeHook.Command);

        exit.ShouldBe(0, error);
    }

    [Theory]
    [InlineData("canonical", true, true)]
    [InlineData("old sample", true, false)]
    [InlineData("post-tool-use", false, false)]
    [InlineData("not-found branch exits 0", true, false)]
    [InlineData("no non-zero branch", true, false)]
    [InlineData("exit forced after the check", true, false)]
    [InlineData("empty", false, false)]
    public void Recognition(string entry, bool scopeHook, bool failClosed)
    {
        var canonical = ScopeHook.Command;
        var command = entry switch
        {
            "canonical" => canonical,
            "old sample" => OldSample,
            "post-tool-use" => "aw hook post-tool-use",
            "not-found branch exits 0" => new Regex("exit 2").Replace(canonical, "exit 0", 1),
            "no non-zero branch" => canonical[..canonical.LastIndexOf(" || {", StringComparison.Ordinal)],
            "exit forced after the check" => canonical + "; true",
            _ => "",
        };

        ScopeHook.IsScopeHook(command).ShouldBe(scopeHook);
        ScopeHook.IsFailClosed(command).ShouldBe(failClosed);
    }

    [Theory]
    [InlineData("exit before the check", "\"$aw_bin\"", "exit 0; \"$aw_bin\"")]
    [InlineData("command before the check", "\"$aw_bin\"", "true || \"$aw_bin\"")]
    [InlineData("substitution before the check", "\"$aw_bin\"", "A=$(exit 0) \"$aw_bin\"")]
    [InlineData("check turned into a comment", "\"$aw_bin\"", "# \"$aw_bin\"")]
    [InlineData("exit forced after the args", "\"$AGENT_ACTOR\"", "\"$AGENT_ACTOR\"; true")]
    [InlineData("args piped away", "\"$AGENT_ACTOR\"", "\"$AGENT_ACTOR\" | cat")]
    [InlineData("failure branch commented out", "\"$AGENT_ACTOR\"", "\"$AGENT_ACTOR\" #")]
    [InlineData("second line", "\"$AGENT_ACTOR\"", "\"$AGENT_ACTOR\"\ntrue")]
    public void Text_inside_the_canonical_ends_is_not_fail_closed(string name, string find, string replacement)
    {
        var command = ScopeHook.Command.Replace(find, replacement);

        command.ShouldNotBe(ScopeHook.Command, name);
        ScopeHook.IsFailClosed(command).ShouldBeFalse(name);
    }

    [Fact]
    public void Env_prefix_and_other_args_stay_fail_closed()
    {
        var command = ScopeHook.Command
            .Replace("\"$aw_bin\"", "A=\"x y\" B='z' C=${HOME}/c D= \"$aw_bin\"")
            .Replace("\"$AGENT_ACTOR\"", "\"$AGENT_ACTOR\" --env-file \"${CLAUDE_PROJECT_DIR}/.agentworkflow/local.env\"");

        ScopeHook.IsFailClosed(command).ShouldBeTrue();
    }

    [Fact]
    public void Command_with_arguments_adds_them_after_the_actor_and_stays_fail_closed()
    {
        var command = ScopeHook.WithArguments("--env-file x");

        command.ShouldBe(ScopeHook.Command.Replace($"\"${ScopeHook.ActorVariable}\"", $"\"${ScopeHook.ActorVariable}\" --env-file x"));
        command.ShouldContain($"--role \"${ScopeHook.RoleVariable}\"");
        ScopeHook.IsScopeHook(command).ShouldBeTrue();
        ScopeHook.IsFailClosed(command).ShouldBeTrue();
    }

    [Theory]
    [InlineData("/home/a b/local.env", "'/home/a b/local.env'")]
    [InlineData("C:\\work\\a b\\local.env", "'C:/work/a b/local.env'")]
    [InlineData("/it's/$HOME/`x`;y", "'/it'\"'\"'s/$HOME/`x`;y'")]
    public void Quote_makes_one_shell_word_with_forward_slashes(string value, string word)
    {
        ScopeHook.Quote(value).ShouldBe(word);
        ScopeHook.IsFailClosed(ScopeHook.WithArguments($"--env-file {ScopeHook.Quote(value)}")).ShouldBeTrue();
    }

    [Theory]
    [InlineData("types:\n  story:\n    file-scope: scope\n", true)]
    [InlineData("types:\n  story:\n    file-scope:   parts.scope  # globs\n", true)]
    [InlineData("types:\n  story:\n    # file-scope: scope\n", false)]
    [InlineData("types:\n  story:\n    file-scope:\n", false)]
    [InlineData("types:\n  story:\n    file-scope: # none\n", false)]
    [InlineData("types:\n  card:\n    initial: todo\n", false)]
    [InlineData("", false)]
    public void File_scope_is_declared_by_a_type_with_a_file_scope_part(string yaml, bool declared) =>
        ScopeHook.DeclaresFileScope(yaml).ShouldBe(declared);

    [Fact]
    public void Guards_list_each_scope_entry_and_say_whether_it_fails_closed()
    {
        var settings = Settings(Group("Edit", Entry(ScopeHook.Command), Entry("./guard.sh hook pre-tool-use"), Entry("./lint.sh")));

        ScopeHook.Guards(settings).ShouldBe(
        [
            "file-scope hook (PreToolUse matcher 'Edit', fail closed)",
            "file-scope hook (PreToolUse matcher 'Edit', not fail closed)",
        ]);
    }

    private const string Args = "--role \"$AGENT_ROLE\" --actor \"$AGENT_ACTOR\"";

    [Fact]
    public void Rewrite_old_aw_entry_to_canonical()
    {
        var (command, timeout, report) = RewriteOne(OldSample, 30);

        command.ShouldBe(ScopeHook.Command.Replace("\"$aw_bin\"", "Store__Kind=\"$STORE_KIND\" \"$aw_bin\""));
        ScopeHook.IsFailClosed(command).ShouldBeTrue();
        timeout.ShouldBe(30);
        report.ShouldBe(["rewrote the file-scope hook (PreToolUse matcher 'Edit') to fail closed"]);
    }

    [Theory]
    [InlineData("", "dotnet dnx AgentWorkflow.Mcp --yes --")]
    [InlineData("", "dotnet dnx AgentWorkflow.Cli --yes --")]
    [InlineData("", "dotnet dnx AgentWorkflow.Mcp --prerelease --source x --")]
    [InlineData("Store__Kind=\"$STORE_KIND\" ", "dotnet dnx AgentWorkflow.Mcp --prerelease --yes --")]
    [InlineData("Store__Kind=\"$STORE_KIND\" ", "dotnet dnx AgentWorkflow.Cli --yes --")]
    public void Rewrite_dnx_shapes(string env, string launch)
    {
        var (command, _, report) = RewriteOne($"{env}{launch} hook pre-tool-use --role r --actor a", 30);

        command.ShouldBe(ScopeHook.Command.Replace("\"$aw_bin\"", env + "\"$aw_bin\"").Replace(Args, "--role r --actor a"));
        report.ShouldHaveSingleItem().ShouldStartWith("rewrote");
    }

    [Theory]
    [InlineData(null, 30)]
    [InlineData("10", 30)]
    [InlineData("30", 30)]
    [InlineData("60", 60)]
    [InlineData("\"90\"", 30)]
    public void Rewrite_timeout_floor(string? before, int after)
    {
        var (_, timeout, _) = RewriteOne(OldSample, before is null ? null : JsonNode.Parse(before));

        timeout.ShouldBe(after);
    }

    [Fact]
    public void Rewrite_is_idempotent()
    {
        var (once, _) = ScopeHook.Rewrite(Settings(Group("Edit", Entry(OldSample))));
        var first = once.ToJsonString();

        var (twice, report) = ScopeHook.Rewrite(once);

        twice.ToJsonString().ShouldBe(first);
        report.ShouldBeEmpty();
        var canonical = Settings(Group("Edit", Entry(ScopeHook.Command, 5)));
        var text = canonical.ToJsonString();
        var (kept, silent) = ScopeHook.Rewrite(canonical);
        kept.ToJsonString().ShouldBe(text);
        silent.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("; true")]
    [InlineData(" | tee log")]
    [InlineData(" && echo ok")]
    [InlineData(" || true")]
    [InlineData(" & ")]
    [InlineData(" > out.txt")]
    [InlineData(" 2>&1")]
    [InlineData(" < in.txt")]
    [InlineData(" $(echo x)")]
    [InlineData(" \"$(echo x)\"")]
    [InlineData(" `echo x`")]
    [InlineData(" #")]
    [InlineData("\ntrue")]
    public void Entry_with_shell_operators_is_kept_with_warning(string tail)
    {
        AssertKept($"aw hook pre-tool-use {Args}{tail}");
        AssertKept($"dotnet dnx AgentWorkflow.Mcp --yes -- hook pre-tool-use {Args}{tail}");
    }

    [Theory]
    [InlineData("./scripts/guard.sh hook pre-tool-use")]
    [InlineData("/usr/local/bin/aw hook pre-tool-use --role r --actor a")]
    [InlineData("C:/tools/aw.exe hook pre-tool-use --role r --actor a")]
    [InlineData("aw.cmd hook pre-tool-use --role r --actor a")]
    [InlineData("pwsh -File guard.ps1 hook pre-tool-use")]
    [InlineData("exit 0; aw hook pre-tool-use --role r --actor a")]
    public void Unrecognised_scope_entry_is_kept_with_warning(string command) => AssertKept(command);

    // Only the exact shipped spelling is rewritten; a hand-typed variant is the user's to replace.
    [Theory]
    [InlineData("AW hook pre-tool-use --role r --actor a")]
    [InlineData("aw  hook  pre-tool-use --role r --actor a")]
    public void Rewrite_matches_command_case_exactly(string command) => AssertKept(command);

    [Fact]
    public void Rewrite_many_entries()
    {
        const string Wrapper = "./guard.sh hook pre-tool-use";
        var settings = Settings(
            Group("Edit", Entry(OldSample), Entry("./lint.sh")),
            Group("Write", Entry($"dotnet dnx AgentWorkflow.Mcp --yes -- hook pre-tool-use {Args}"), Entry(Wrapper)));

        var (root, report) = ScopeHook.Rewrite(settings);

        var groups = root["hooks"]!["PreToolUse"]!.AsArray();
        groups.Select(g => g!["matcher"]!.GetValue<string>()).ShouldBe(["Edit", "Write"]);
        groups.SelectMany(g => g!["hooks"]!.AsArray()).Select(e => e!["command"]!.GetValue<string>()).ShouldBe(
            [ScopeHook.Command.Replace("\"$aw_bin\"", "Store__Kind=\"$STORE_KIND\" \"$aw_bin\""), "./lint.sh", ScopeHook.Command, Wrapper]);
        report.Select(l => l.Split(' ')[0]).ShouldBe(["rewrote", "rewrote", "warning:"]);
    }

    [Theory]
    [InlineData("""{"hooks":[]}""")]
    [InlineData("""{"hooks":{"PreToolUse":{}}}""")]
    [InlineData("""{"hooks":{"PreToolUse":[{"matcher":"Edit"}]}}""")]
    [InlineData("""{"hooks":{"PreToolUse":[{"hooks":[{"command":5},{"command":null},{},"aw hook pre-tool-use"]}]}}""")]
    [InlineData("""{"hooks":{"PreToolUse":["aw hook pre-tool-use"]}}""")]
    public void Rewrite_tolerates_malformed_shape(string json)
    {
        var (root, report) = ScopeHook.Rewrite(JsonNode.Parse(json)!.AsObject());

        root.ToJsonString().ShouldBe(json);
        report.ShouldBeEmpty();
    }

    [Fact]
    public void Rewrite_keeps_env_prefix_with_quotes_and_spaces()
    {
        var (command, _, _) = RewriteOne($"A=\"x y\" B='z' aw hook pre-tool-use {Args}", 30);

        command.ShouldBe(ScopeHook.Command.Replace("\"$aw_bin\"", "A=\"x y\" B='z' \"$aw_bin\""));
    }

    [Fact]
    public void Rewrite_does_not_touch_post_tool_use()
    {
        var json = """{"hooks":{"PostToolUse":[{"matcher":"Bash","hooks":[{"command":"aw hook post-tool-use"}]}]}}""";

        var (root, report) = ScopeHook.Rewrite(JsonNode.Parse(json)!.AsObject());

        root.ToJsonString().ShouldBe(json);
        report.ShouldBeEmpty();
    }

    private static JsonObject Entry(string command, JsonNode? timeout = null)
    {
        var entry = new JsonObject { ["type"] = "command", ["command"] = command };
        if (timeout is not null)
        {
            entry["timeout"] = timeout;
        }

        return entry;
    }

    private static JsonObject Group(string matcher, params JsonObject[] entries) =>
        new() { ["matcher"] = matcher, ["hooks"] = new JsonArray([.. entries]) };

    private static JsonObject Settings(params JsonObject[] groups) =>
        new() { ["hooks"] = new JsonObject { ["PreToolUse"] = new JsonArray([.. groups]) } };

    // Through text, as setup reads the file.
    private static (string Command, int? Timeout, IReadOnlyList<string> Report) RewriteOne(string command, JsonNode? timeout)
    {
        var parsed = JsonNode.Parse(Settings(Group("Edit", Entry(command, timeout))).ToJsonString())!.AsObject();
        var (root, report) = ScopeHook.Rewrite(parsed);
        var entry = JsonNode.Parse(root.ToJsonString())!["hooks"]!["PreToolUse"]![0]!["hooks"]![0]!;
        return (entry["command"]!.GetValue<string>(), entry["timeout"]?.GetValue<int>(), report);
    }

    private static void AssertKept(string command)
    {
        var settings = Settings(Group("Edit", Entry(command, 5)));
        var before = settings.ToJsonString();

        var (root, report) = ScopeHook.Rewrite(settings);

        root.ToJsonString().ShouldBe(before);
        report.ShouldBe(["warning: the file-scope hook (PreToolUse matcher 'Edit') is not recognised as fail-closed, replace with the sample entry"]);
    }

    private void Stub(string name, int exit, string? error = null)
    {
        var script = name.EndsWith(".cmd", StringComparison.Ordinal)
            ? $"@echo off\r\n{(error is null ? "" : $">&2 echo {error}\r\n")}@exit /b {exit}\r\n"
            : $"#!/bin/sh\n{(error is null ? "" : $"echo '{error}' >&2\n")}exit {exit}\n";
        Write(name, script);
    }

    private void Write(string name, string script)
    {
        var path = Path.Combine(_bin, name);
        File.WriteAllText(path, script);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // Windows: bash, not sh, because in POSIX mode `command -v` skips aw.cmd (not marked executable there).
    // usr/bin and not bin: the latter's launcher adds its own folders to PATH, so a missing aw could not be staged.
    internal static string Shell()
    {
        var shell = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "usr", "bin", "bash.exe")
            : "/bin/sh";
        Assert.SkipUnless(File.Exists(shell), $"No hook shell at {shell}.");
        return shell;
    }

    private (int Exit, string Error) Run(string command, Dictionary<string, string>? env = null)
    {
        var info = new ProcessStartInfo(Shell()) { RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = _bin };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(command);
        info.Environment["PATH"] = _bin;
        foreach (var (key, value) in env ?? [])
        {
            info.Environment[key] = value;
        }

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        output.Wait();
        return (process.ExitCode, error);
    }
}
