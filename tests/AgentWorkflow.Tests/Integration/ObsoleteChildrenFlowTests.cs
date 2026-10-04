using AgentWorkflow.Application;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Integration;

// kanban.reviewed: obsolete children count toward story gates and advances without becoming dependency-satisfying.
public sealed class ObsoleteChildrenFlowTests : IAsyncDisposable
{
    private const string Story = "AW-US-1";
    private static readonly string Nl = Environment.NewLine;

    private static Dictionary<string, object?> Clean => new() { ["outcome"] = "clean", ["findings"] = Array.Empty<object>() };

    private readonly CommandPipeline _p = new(Path.Combine(SampleDir, "kanban.reviewed.workflow.yaml"));

    public ValueTask DisposeAsync() => _p.DisposeAsync();

    private void Add(string id, string type, string state, string extra = "") =>
        _p.Vault.Add(id, Notes.Typed(type, state, $"parent: \"[[{Story}]]\"\n{extra}"));

    private async Task State(string id, string expected) => (await _p.Stored(id)).State.Value.ShouldBe(expected, id);

    private Task<System.Text.Json.JsonElement> Human(string item, string trigger) => Pipeline.Ok(_p.Submit("human", "jo", item, trigger));

    private async Task Approve(string role) => await Pipeline.Ok(_p.Submit(role, $"{role}-1", (await _p.Claim(role, $"{role}-1")).GetProperty("item").GetString()!, "approved", Clean));

    [Fact]
    public async Task A_story_with_a_stale_cancelled_set_and_a_current_done_set_reaches_done()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "in-progress"));
        Add("AW-T-1", "task", "backlog");
        Add("AW-CR-1", "code-review", "pending");
        Add("AW-SR-1", "security-review", "pending");
        Add("AW-T-2", "task", "done");
        Add("AW-CR-2", "code-review", "passed");
        Add("AW-SR-2", "security-review", "passed");

        await Human("AW-T-1", "obsoleted");
        await State(Story, "in-review");

        (await _p.Errors(_p.Submit("human", "jo", Story, "closed-no-change"))).ShouldContain("rollup-blocked");

        await Human("AW-CR-1", "obsoleted");
        await Human("AW-SR-1", "obsoleted");
        await Human(Story, "closed-no-change");

        await State(Story, "done");
    }

    // Documents accepted behaviour, not a requirement: min counts obsolete children, so a human who
    // cancels every task lets the story advance. Agents cannot obsolete, and story-defined.json forces
    // at least one child of each type on every architect submit.
    [Fact]
    public async Task All_obsolete_children_satisfy_the_tasks_complete_advance()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "in-progress"));
        Add("AW-T-1", "task", "obsolete");
        Add("AW-T-2", "task", "backlog");

        await Human("AW-T-2", "obsoleted");

        await State(Story, "in-review");
    }

    [Fact]
    public async Task All_obsolete_children_satisfy_the_test_planned_gate()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "plan-review"));
        Add("AW-T-1", "task", "obsolete");
        Add("AW-CR-1", "code-review", "obsolete");
        Add("AW-SR-1", "security-review", "obsolete");

        await Approve("spec-reviewer");

        await State(Story, "test-planned");
    }

    [Fact]
    public async Task A_mixed_set_with_live_and_obsolete_children_passes_the_test_planned_gate()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "plan-review"));
        Add("AW-T-1", "task", "obsolete");
        Add("AW-T-2", "task", "backlog");
        Add("AW-CR-1", "code-review", "obsolete");
        Add("AW-CR-2", "code-review", "pending");
        Add("AW-SR-1", "security-review", "pending");

        await Approve("spec-reviewer");

        await State(Story, "test-planned");
    }

    [Fact]
    public async Task A_child_outside_the_listed_states_still_blocks_the_test_planned_gate()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "plan-review"));
        Add("AW-T-1", "task", "obsolete");
        Add("AW-T-2", "task", "in-review");
        Add("AW-CR-1", "code-review", "pending");
        Add("AW-SR-1", "security-review", "pending");
        await _p.Claim("spec-reviewer", "spec-reviewer-1");

        (await _p.Errors(_p.Submit("spec-reviewer", "spec-reviewer-1", Story, "approved", Clean))).ShouldContain("rollup-blocked");

        await State(Story, "plan-review");
    }

    [Fact]
    public async Task A_dev_cannot_obsolete_the_tasks_to_move_the_story_on()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "in-progress"));
        Add("AW-T-1", "task", "backlog");
        Add("AW-T-2", "task", "backlog");

        foreach (var task in new[] { "AW-T-1", "AW-T-2" })
        {
            (await _p.Errors(_p.Submit("dev", "d1", task, "obsoleted"))).ShouldContain("role-denied");
        }

        await State(Story, "in-progress");
    }

    [Theory]
    [InlineData("code-reviewer", "code-review", "AW-CR-1")]
    [InlineData("security-reviewer", "security-review", "AW-SR-1")]
    public async Task A_reviewer_cannot_obsolete_its_own_review_to_get_the_story_done(string role, string type, string id)
    {
        _p.Vault.Add(Story, Notes.Typed("story", "in-review"));
        Add(id, type, "pending");

        (await _p.Errors(_p.Submit(role, $"{role}-1", id, "obsoleted"))).ShouldContain("role-denied");
        (await _p.Errors(_p.Submit("human", "jo", Story, "closed-no-change"))).ShouldContain("rollup-blocked");

        await State(Story, "in-review");
    }

    [Theory]
    [InlineData("pending", "passed")]
    [InlineData("passed", "pending")]
    [InlineData("changes-requested", "passed")]
    public async Task A_human_cannot_approve_a_story_into_merging_while_a_review_is_unresolved(string code, string security)
    {
        _p.Vault.Add(Story, Notes.Typed("story", "in-review"));
        Add("AW-CR-1", "code-review", code);
        Add("AW-SR-1", "security-review", security);

        (await _p.Errors(_p.Submit("human", "jo", Story, "approved"))).ShouldContain("rollup-blocked");

        await State(Story, "in-review");
    }

    [Theory]
    [InlineData("passed", "passed")]
    [InlineData("obsolete", "passed")]
    [InlineData("passed", "obsolete")]
    public async Task A_human_can_approve_a_story_into_merging_once_every_review_is_passed_or_obsolete(string code, string security)
    {
        _p.Vault.Add(Story, Notes.Typed("story", "in-review"));
        Add("AW-CR-1", "code-review", code);
        Add("AW-SR-1", "security-review", security);

        await Human(Story, "approved");

        await State(Story, "merging");
    }

    [Fact]
    public async Task A_dependant_of_an_obsolete_task_stays_blocked_and_is_not_ready()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "in-progress"));
        Add("AW-T-1", "task", "backlog");
        Add("AW-T-2", "task", "backlog", "depends-on: [\"[[AW-T-1]]\"]");
        await Human("AW-T-1", "obsoleted");

        (await _p.As("dev", "d1", ToolNames.ListReadyWork, new() { ["role"] = "dev" })).ToString().ShouldNotContain("AW-T-2");
        (await _p.Errors(_p.CallAsync("dev", "d1", ToolNames.ClaimNext, new() { ["role"] = "dev" }))).ShouldBe(["no-ready-task", "dependency-unmet"]);
    }

    public static TheoryData<string> MissingChildType() => new() { "task", "code-review", "security-review" };

    private static Dictionary<string, object?> Children(params string[] omit)
    {
        var all = new Dictionary<string, object?>
        {
            ["task"] = new[] { new { title = "Build it" } },
            ["code-review"] = new[] { new { title = "Code review" } },
            ["security-review"] = new[] { new { title = "Security review" } },
        };
        foreach (var type in omit)
        {
            all.Remove(type);
        }

        return new() { ["technical-direction"] = "One server.", ["children"] = all };
    }

    // The guard that an all-obsolete set cannot arise from an agent path: every architect submit carries at least one of each.
    [Theory]
    [MemberData(nameof(MissingChildType))]
    public async Task An_architect_submit_without_a_child_of_each_type_is_rejected(string omitted)
    {
        _p.Vault.Add(Story, Notes.Typed("story", "defined", body: "## Description" + Nl + "x" + Nl));
        var item = (await _p.Claim("architect", "arch-1")).GetProperty("item").GetString()!;

        (await _p.Errors(_p.Submit("architect", "arch-1", item, "drafted", Children(omitted)))).ShouldContain("schema-invalid");
    }

    [Fact]
    public async Task An_architect_submit_with_an_empty_task_list_is_rejected()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "defined", body: "## Description" + Nl + "x" + Nl));
        var item = (await _p.Claim("architect", "arch-1")).GetProperty("item").GetString()!;
        var output = Children();
        ((Dictionary<string, object?>)output["children"]!)["task"] = Array.Empty<object>();

        (await _p.Errors(_p.Submit("architect", "arch-1", item, "drafted", output))).ShouldContain("schema-invalid");
    }

    [Fact]
    public async Task An_architect_submit_with_one_child_of_each_type_is_accepted()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "defined", body: "## Description" + Nl + "x" + Nl));
        var item = (await _p.Claim("architect", "arch-1")).GetProperty("item").GetString()!;

        await Pipeline.Ok(_p.Submit("architect", "arch-1", item, "drafted", Children()));

        await State(Story, "design-review");
    }

    [Theory]
    [InlineData("passed", "obsolete", "reviewed")]
    [InlineData("obsolete", "obsolete", "reviewed")]
    [InlineData("passed", "pending", "under-review")]
    public async Task The_reviewed_label_counts_obsolete_reviews(string code, string security, string expected)
    {
        _p.Vault.Add(Story, Notes.Typed("story", "in-review"));
        Add("AW-CR-1", "code-review", code);
        Add("AW-SR-1", "security-review", security);

        var derived = await _p.As("dev", "d1", ToolNames.GetDerivedState, new() { ["item"] = Story });

        derived.ToString().ShouldContain(expected);
    }
}
