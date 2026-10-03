using System.Text.Json;
using AgentWorkflow.Mcp.Cli;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Cli;

public sealed class RepeatedCommandHookTests : IDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aw-hook-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    private static string Input(string command, string session = "s1", string tool = "Bash") =>
        JsonSerializer.Serialize(new { session_id = session, hook_event_name = "PostToolUse", tool_name = tool, tool_input = new { command } });

    private async Task<(int Code, string Stderr)> Run(string stdin, int threshold = 3)
    {
        using var err = new StringWriter();
        var code = await new RepeatedCommandHook(_dir, threshold).RunAsync(new StringReader(stdin), err, Ct);
        return (code, err.ToString());
    }

    [Fact]
    public async Task The_threshold_run_nudges_once()
    {
        (await Run(Input("dotnet build"))).Code.ShouldBe(RepeatedCommandHook.Ok);
        (await Run(Input("dotnet build"))).Code.ShouldBe(RepeatedCommandHook.Ok);
        var third = await Run(Input("dotnet build"));
        third.Code.ShouldBe(RepeatedCommandHook.Nudge);
        third.Stderr.ShouldContain("dotnet build");
        (await Run(Input("dotnet build"))).Code.ShouldBe(RepeatedCommandHook.Ok);
    }

    [Fact]
    public async Task Whitespace_differences_count_as_the_same_command()
    {
        await Run(Input("git  status"));
        await Run(Input(" git status "));
        (await Run(Input("git status"))).Code.ShouldBe(RepeatedCommandHook.Nudge);
    }

    [Fact]
    public async Task Sessions_are_counted_apart()
    {
        await Run(Input("ls", "a"));
        await Run(Input("ls", "b"));
        (await Run(Input("ls", "a"))).Code.ShouldBe(RepeatedCommandHook.Ok);
    }

    [Fact]
    public async Task Other_tools_and_bad_input_are_ignored()
    {
        for (var i = 0; i < 4; i++)
        {
            (await Run(Input("x", tool: "Edit"))).Code.ShouldBe(RepeatedCommandHook.Ok);
        }

        (await Run("not json")).Code.ShouldBe(RepeatedCommandHook.Ok);
        (await Run("{}")).Code.ShouldBe(RepeatedCommandHook.Ok);
    }

    [Fact]
    public async Task An_unwritable_state_dir_never_blocks()
    {
        var file = Path.Combine(Path.GetTempPath(), "aw-hook-file-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(file, "x", Ct);
        try
        {
            using var err = new StringWriter();
            var code = await new RepeatedCommandHook(file, 3).RunAsync(new StringReader(Input("ls")), err, Ct);
            code.ShouldBe(RepeatedCommandHook.Ok);
        }
        finally
        {
            File.Delete(file);
        }
    }
}
