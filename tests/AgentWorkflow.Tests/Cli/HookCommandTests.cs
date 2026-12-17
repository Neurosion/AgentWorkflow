using System.Diagnostics;
using System.Text.Json;
using AgentWorkflow.Cli;
using AgentWorkflow.Tests.Mcp.Reading;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

public sealed class HookCommandTests : IDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly TempRepo _repo = new();
    private readonly Dictionary<string, string?> _config = TestServer.Config();

    public void Dispose() => _repo.Dispose();

    [Theory]
    [InlineData("--role", "help", "--actor", "a")]
    [InlineData("--role", "dev", "--actor", "--help")]
    [InlineData("--role", "dev", "--actor", "-h")]
    [InlineData("--role", "dev", "--actor", "-?")]
    [InlineData("--role", "dev", "--actor", "a", "--workflow-id", "help")]
    [InlineData("--help")]
    [InlineData("help")]
    public void A_help_word_after_pre_tool_use_is_never_a_help_request(params string[] options) =>
        HookCommand.IsHelp(["hook", "pre-tool-use", .. options]).ShouldBeFalse();

    [Fact]
    public void Missing_role_names_the_flag_and_variable() =>
        HookCommand.MissingIdentity("", "a").ShouldBe(
            "File scope blocked the edit: no role given (--role is empty; set AGENT_ROLE in the agent's environment)");

    [Theory]
    [InlineData("dev", "")]
    [InlineData("dev", "  ")]
    [InlineData("dev", null)]
    public void Missing_actor_names_the_flag_and_variable(string role, string? actor)
    {
        var message = HookCommand.MissingIdentity(role, actor);

        message.ShouldNotBeNull().ShouldContain("--actor");
        message.ShouldContain("AGENT_ACTOR");
        message.ShouldNotContain("AGENT_ROLE");
    }

    [Fact]
    public void Both_missing_are_named_in_one_message()
    {
        var message = HookCommand.MissingIdentity("  ", null);

        message.ShouldNotBeNull().ShouldContain("AGENT_ROLE");
        message.ShouldContain("AGENT_ACTOR");
    }

    [Fact]
    public void Present_identity_is_not_missing() => HookCommand.MissingIdentity("dev", "a").ShouldBeNull();

    [Theory]
    [InlineData("--role", "", "--actor", "a")]
    [InlineData("--role", "dev", "--actor", "")]
    public async Task Pre_tool_use_with_blank_identity_blocks_before_the_check(params string[] options)
    {
        var (code, _, stderr) = await RunAw(["hook", "pre-tool-use", .. options]);

        code.ShouldBe(2, stderr);
        stderr.ShouldContain("File scope blocked the edit: no ");
        stderr.ShouldNotContain("no-file-scope");
    }

    // Runs the built command, because the usage shortcut sits in the entry point, ahead of the check.
    [Theory]
    [InlineData("help")]
    [InlineData("--actor=help", "--help")]
    [InlineData("-h")]
    [InlineData("-?")]
    public async Task Pre_tool_use_with_a_help_word_checks_the_edit_and_blocks_it(params string[] extra)
    {
        var (code, stdout, stderr) = await RunAw(["hook", "pre-tool-use", "--role", "dev", "--actor", "help", .. extra]);

        code.ShouldBe(2, stderr);
        stderr.ShouldContain("no-file-scope");
        stdout.ShouldBeEmpty();
    }

    private async Task<(int Code, string Stdout, string Stderr)> RunAw(string[] args)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _repo.Root,
        };
        foreach (var argument in (string[])[Path.Combine(AppContext.BaseDirectory, "AgentWorkflow.Cli.dll"), .. args])
        {
            info.ArgumentList.Add(argument);
        }

        foreach (var (key, value) in _config)
        {
            info.Environment[key.Replace(":", "__")] = value;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        using var process = Process.Start(info)!;
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
            var edit = new { cwd = _repo.Root, hook_event_name = "PreToolUse", tool_name = "Edit", tool_input = new { file_path = "src/A/x.cs" } };
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(edit));
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);

            return (process.ExitCode, await stdout, await stderr);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }
}
