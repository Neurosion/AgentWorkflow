using AgentWorkflow.Application;
using AgentWorkflow.Application.Context;
using AgentWorkflow.Application.Enforcement.Claiming;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Tests.Application.Context;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Application.Enforcement;

public class ExpireLeasesTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly InMemoryReader _reader = new();
    private readonly IWriter<WorkItemId, WorkItem> _writer = Substitute.For<IWriter<WorkItemId, WorkItem>>();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly IWorkflowRuntime _runtime;

    public ExpireLeasesTests()
    {
        _writer.SaveAsync(default!, default, Ct).ReturnsForAnyArgs(Outcome.Ok(new ConcurrencyToken("v-next")));
        var loaded = WorkflowYaml.Loaded(WorkflowYaml.Parse(TreeLoaderTests.Tree));
        _runtime = Substitute.For<IWorkflowRuntime>();
        _runtime.Definition.Returns(loaded.Definition);
        _runtime.Policy.Returns(new WorkflowPolicy(loaded.Guards));
    }

    private Task Sweep() => ClaimFactory.Expiry(_reader, _writer, _runtime, _time).SweepAsync(Ct);

    private static WorkItem Job(string id, Lease? lease) => Item(id, "job", "working", lease: lease);

    [Fact]
    public async Task An_item_whose_lease_lapsed_in_a_claimed_state_is_taken_back_and_released()
    {
        var lapsed = Job("J1", new Lease(new("dev-1"), Now.AddMinutes(-1)));
        _reader.Add(lapsed);

        await Sweep();

        lapsed.State.Value.ShouldBe("open");
        lapsed.Lease.ShouldBeNull();
        lapsed.Transitions[^1].Role.ShouldBe(WorkflowRoles.System);
        await _writer.Received(1).SaveAsync(lapsed, Arg.Any<ConcurrencyToken?>(), Ct);
    }

    [Fact]
    public async Task An_item_with_a_live_lease_is_left_alone()
    {
        var live = Job("J1", new Lease(new("dev-1"), Now.AddMinutes(5)));
        _reader.Add(live);

        await Sweep();

        live.State.Value.ShouldBe("working");
        await _writer.DidNotReceiveWithAnyArgs().SaveAsync(default!, default, Ct);
    }

    [Fact]
    public async Task An_item_in_a_claimed_state_with_no_lease_is_taken_back()
    {
        var orphan = Job("J1", null);
        _reader.Add(orphan);

        await Sweep();

        orphan.State.Value.ShouldBe("open");
    }
}
