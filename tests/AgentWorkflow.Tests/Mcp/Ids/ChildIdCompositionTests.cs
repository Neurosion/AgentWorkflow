using AgentWorkflow.Application.Ids;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Infrastructure.Obsidian.Ids;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Ids;

// TP-312 (startup), TP-316 (composition)
public class ChildIdCompositionTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly string[] Args = ["--role", "dev", "--actor", "dev-1"];

    [Fact]
    public void Resolves_the_allocator_and_reservation_with_bound_options()
    {
        var config = TestServer.Config();
        config["IdAllocation:MaxAttempts"] = "3";
        config["IdAllocation:BaseDelay"] = "00:00:00.010";
        using var host = TestServer.Build(Args, config);

        host.Services.GetRequiredService<IChildIdAllocator>().ShouldBeOfType<ObsidianChildIdAllocator>();
        host.Services.GetRequiredService<ChildIdReservation>().ShouldNotBeNull();
        var options = host.Services.GetRequiredService<IOptions<IdAllocationOptions>>().Value;
        options.MaxAttempts.ShouldBe(3);
        options.BaseDelay.ShouldBe(TimeSpan.FromMilliseconds(10));
        options.MaxDelay.ShouldBe(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Invalid_options_fail_startup_reporting_every_problem()
    {
        var config = TestServer.Config();
        config["IdAllocation:MaxAttempts"] = "0";
        config["IdAllocation:BaseDelay"] = "00:00:02";
        using var host = TestServer.Build(Args, config);

        var failure = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync(Ct));

        failure.Failures.Count().ShouldBe(2);
    }
}
