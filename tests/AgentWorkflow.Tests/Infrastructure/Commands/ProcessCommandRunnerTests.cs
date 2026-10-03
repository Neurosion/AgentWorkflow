using AgentWorkflow.Application.Commands;
using AgentWorkflow.Infrastructure.Commands;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Commands;

// `dotnet` is the one executable every test host is guaranteed to have.
public class ProcessCommandRunnerTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static CommandInvocation Dotnet(string[] args, TimeSpan? timeout = null, int max = 4000) =>
        new("dotnet", args, null, timeout ?? TimeSpan.FromSeconds(60), max, []);

    [Fact]
    public void Exists_is_true_for_a_file_or_directory_and_false_otherwise()
    {
        var runner = new ProcessCommandRunner();

        runner.Exists(AppContext.BaseDirectory).ShouldBeTrue();
        runner.Exists(Path.Combine(AppContext.BaseDirectory, "AgentWorkflow.Tests.dll")).ShouldBeTrue();
        runner.Exists(Path.Combine(AppContext.BaseDirectory, "no-such-entry")).ShouldBeFalse();
    }

    [Fact]
    public async Task Success_returns_exit_zero_and_the_output()
    {
        var result = await new ProcessCommandRunner().RunAsync(Dotnet(["--version"]), Ct);

        result.ExitCode.ShouldBe(0);
        result.Output.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task Failure_returns_the_nonzero_exit_code()
    {
        (await new ProcessCommandRunner().RunAsync(Dotnet(["no-such-subcommand-xyz"]), Ct)).ExitCode.ShouldNotBe(0);
    }

    [Fact]
    public async Task Output_is_cut_to_its_tail()
    {
        var result = await new ProcessCommandRunner().RunAsync(Dotnet(["--info"], max: 20), Ct);

        result.Output.Length.ShouldBeLessThanOrEqualTo(20);
    }

    [Fact]
    public async Task A_command_past_its_deadline_is_killed()
    {
        var result = await new ProcessCommandRunner().RunAsync(Dotnet(["--info"], TimeSpan.FromMilliseconds(1)), Ct);

        result.TimedOut.ShouldBeTrue();
    }

    [Fact]
    public async Task A_missing_executable_fails_instead_of_throwing()
    {
        var result = await new ProcessCommandRunner().RunAsync(Dotnet([]) with { Executable = "no-such-exe-xyz" }, Ct);

        result.ExitCode.ShouldBe(-1);
        result.Output.ShouldContain("Could not start");
    }

    [Fact]
    public async Task Env_literals_and_remaps_reach_the_child()
    {
        Environment.SetEnvironmentVariable("AW_TEST_SOURCE", "from-server");
        Environment.SetEnvironmentVariable("AW_SECRET", "hunter2");
        var result = await new ProcessCommandRunner().RunAsync(
            new(Shell(), EchoArgs("AW_LITERAL", "AW_MAPPED", "AW_SECRET"), null, TimeSpan.FromSeconds(60), 4000,
                [new("AW_LITERAL", "lit", null), new("AW_MAPPED", null, "AW_TEST_SOURCE")]), Ct);

        result.Output.ShouldContain("lit");
        result.Output.ShouldContain("from-server");
        result.Output.ShouldNotContain("hunter2");
    }

    // Test-only: a real shell is the simplest portable way to print child env. Not a catalog entry.
    private static string Shell() => OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";

    private static string[] EchoArgs(params string[] names) => OperatingSystem.IsWindows()
        ? ["/c", string.Join(" & ", names.Select(n => $"echo %{n}%"))]
        : ["-c", string.Join("; ", names.Select(n => $"echo \"${n}\""))];
}
