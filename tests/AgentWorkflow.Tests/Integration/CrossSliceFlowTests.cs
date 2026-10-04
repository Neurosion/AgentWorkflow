using AgentWorkflow.Application;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;
using Shouldly;

namespace AgentWorkflow.Tests.Integration;

// Behaviours that span slices (ask/answer/resume, planned submits), through the real server over stdio.
public sealed class CrossSliceFlowTests : IAsyncDisposable
{
    private const string Spike = "AW-SP-1";

    private readonly CommandPipeline _p = new(Path.Combine(SampleDir, "kanban.reviewed.workflow.yaml"));

    public ValueTask DisposeAsync() => _p.DisposeAsync();

    [Fact]
    public async Task Ask_parks_the_item_on_a_decision_and_the_answer_resumes_it_with_the_lease_kept()
    {
        _p.Vault.Add(Spike, Notes.Typed("spike", "backlog", body: "## Description\nWhich queue fits?\n"));
        await using (var architect = await _p.Session("architect", "arch-1"))
        {
            await Pipeline.Ok(architect.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "architect" }));
            await Pipeline.Ok(architect.CallAsync(ToolNames.Submit, new()
            {
                ["item"] = Spike,
                ["trigger"] = "ask",
                ["output"] = new Dictionary<string, object?> { ["children"] = new Dictionary<string, object?> { ["decision"] = new[] { new { title = "Outbox or polling?" } } } },
            }));
        }

        (await _p.Stored(Spike)).State.Value.ShouldBe("awaiting-decision");
        var decision = (await Pipeline.Ok(await OpenDecisions())).GetProperty("items").EnumerateArray().ShouldHaveSingleItem()
            .GetProperty("id").GetString()!;

        await _p.As("human", "jo", ToolNames.Submit, new()
        {
            ["item"] = decision,
            ["trigger"] = "answer",
            ["output"] = new Dictionary<string, object?> { ["answer"] = "Outbox." },
        });

        var resumed = await _p.Stored(Spike);
        resumed.State.Value.ShouldBe("backlog");
        resumed.Lease.ShouldNotBeNull();
        (await _p.Stored(decision)).State.Value.ShouldBe("answered");
    }

    [Fact]
    public async Task Dry_run_plans_the_submit_and_writes_nothing()
    {
        _p.Vault.Add(Spike, Notes.Typed("spike", "backlog", body: "## Description\nWhich queue fits?\n"));
        await using var architect = await _p.Session("architect", "arch-1");
        await Pipeline.Ok(architect.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "architect" }));
        var before = (await _p.Stored(Spike)).Transitions.Count;

        await Pipeline.Ok(architect.CallAsync(ToolNames.Submit, new()
        {
            ["item"] = Spike,
            ["output"] = new Dictionary<string, object?> { ["answer"] = "Outbox." },
            ["dryRun"] = true,
        }));

        var stored = await _p.Stored(Spike);
        stored.State.Value.ShouldBe("backlog");
        stored.Transitions.Count.ShouldBe(before);
    }

    private const string Lapsed = "lease:\n  owner: arch-1\n  expires: 2020-01-01T00:00:00Z";
    private const string SpikeBody = "## Description\nWhich queue fits?\n";

    [Fact]
    public async Task A_lapsed_lease_cannot_submit_and_another_agent_takes_the_item_over()
    {
        _p.Vault.Add(Spike, Notes.Typed("spike", "backlog", Lapsed, SpikeBody));

        await using var other = await _p.Session("architect", "arch-2");
        (await Pipeline.Errors(other.CallAsync(ToolNames.Submit, new() { ["item"] = Spike, ["output"] = new Dictionary<string, object?> { ["answer"] = "Outbox." } })))
            .ShouldContain("lease-held");
        (await Pipeline.Ok(other.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "architect" }))).GetProperty("item").GetString().ShouldBe(Spike);
        (await _p.Stored(Spike)).Lease!.Owner.Value.ShouldBe("arch-2");
    }

    [Fact]
    public async Task An_item_in_a_state_the_workflow_does_not_declare_is_reported_not_repaired()
    {
        _p.Vault.Add(Spike, Notes.Typed("spike", "limbo"));
        var before = _p.Vault.Markdown(Spike);

        await using var human = await _p.Session("human", "jo");
        var view = await Pipeline.Ok(human.CallAsync(ToolNames.GetWorkItem, new() { ["item"] = Spike }));

        view.ToString().ShouldContain("undeclared-state");
        _p.Vault.Markdown(Spike).ShouldBe(before);
    }
    private async Task<Task<ModelContextProtocol.Protocol.CallToolResult>> OpenDecisions()
    {
        var human = await _p.Session("human", "jo");
        return human.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = new Dictionary<string, string?> { ["type"] = "decision", ["status"] = "open" } });
    }
}
