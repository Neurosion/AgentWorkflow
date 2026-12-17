using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Cli;
using AgentWorkflow.Mcp.Composition;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Run;

// Composition of `run`: which agent a role gets, and what a launch is given.
public sealed class RunHostTests : IDisposable
{
    private readonly RunFixture _fx = new(RunFixture.TwoRoleWorkflow);

    public void Dispose() => _fx.Dispose();

    // Each role starts the agent mapped to it, with its own prompt, in the configured working directory.
    [Fact]
    public async Task Each_role_starts_its_own_mapped_agent_with_a_prompt_for_that_role()
    {
        _fx.Item("AW-ST-1");
        _fx.Item("AW-ST-2", "review");
        var dev = _fx.Stub("dev-agent");
        var qa = _fx.Stub("qa-agent");
        var agents = new Dictionary<string, string> { ["dev-agent"] = RunFixture.Spec(dev.Command, dev.Args), ["qa-agent"] = RunFixture.Spec(qa.Command, qa.Args) };
        var roles = new Dictionary<string, string> { ["dev"] = "dev-agent", ["qa"] = "qa-agent" };
        var stdout = new StringWriter();

        var exit = await RunCommand.RunAsync(
            () => _fx.Host(stdout, _fx.Args(agents, roles, "--Run:Retry:Max", "1")), stdout, new StringWriter(), TestContext.Current.CancellationToken);

        exit.ShouldBe(0, stdout.ToString());
        var devSeen = File.ReadAllText(dev.Marker);
        var qaSeen = File.ReadAllText(qa.Marker);
        devSeen.ShouldContain("You are the dev for work item AW-ST-1");
        devSeen.ShouldNotContain("AW-ST-2");
        qaSeen.ShouldContain("You are the qa for work item AW-ST-2");
        qaSeen.ShouldNotContain("AW-ST-1");
        qaSeen.ShouldContain("stage review");
    }

    // The store port is EngineRunWork itself; read failures are the scheduler's to handle, not a wrapper's.
    [Fact]
    public void The_run_resolves_the_store_port_to_EngineRunWork_with_no_wrapper()
    {
        using var host = _fx.Host(TextWriter.Null, _fx.Args());

        host.Services.GetRequiredService<IRunWork>().ShouldBeOfType<EngineRunWork>();
    }

    // The run log the scheduler writes to also feeds the run token and turn counters.
    [Fact]
    public void The_run_log_is_wrapped_to_record_run_metrics()
    {
        using var host = _fx.Host(new StringWriter(), _fx.Args());

        host.Services.GetService(typeof(IRunLog)).ShouldBeOfType<AgentWorkflow.Cli.Agents.Run.LaunchTelemetryRunLog>();
    }
}
