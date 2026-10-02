using AgentWorkflow.Application;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Application.ToolNames;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Application.Reading;

public class RoleToolsTests
{
    private static readonly string[] AgentBase = [GetWorkItem, QueryWorkItems, GetContext, GetDerivedState, ListPermittedActions, WorkflowState, WorkflowSummary, GetWorkflow, GetWorkflowDiagram, GetRoleTools, ListReadyWork, RaiseFlag, AskDecision];

    // TP-84: sample roles. check_file_scope: dev and code-reviewer own stages on the file-scoped task type.
    public static TheoryData<string, string[]> SampleRoles => new()
    {
        { "business-analyst", [.. AgentBase, ClaimNext, Submit] },
        { "architect", [.. AgentBase, ClaimNext, Submit] },
        { "qa", [.. AgentBase, ClaimNext, Submit] },
        { "dev", [.. AgentBase, ClaimNext, Submit, CheckFileScope, OpenWorktree] },
        { "code-reviewer", [.. AgentBase, ClaimNext, Submit, CheckFileScope, OpenWorktree] },
        { "security-reviewer", [.. AgentBase, ClaimNext, Submit] },
        { "human", [.. ToolNames.Read, Submit, AnswerDecision, Assign] },
    };

    [Theory]
    [MemberData(nameof(SampleRoles))]
    public void Sample_role_gets_exactly_its_tools(string role, string[] expected) =>
        RoleTools.For(Definition, new RoleName(role)).ShouldBe(expected, ignoreOrder: true);

    // TP-84: the theory covers every session role the sample declares, so a new role can't go unchecked.
    [Fact]
    public void Theory_covers_every_sample_role() =>
        RoleTools.Roles(Definition).Select(r => r.Value).ShouldBe(SampleRoles.Select(r => (string)r.Data.Item1), ignoreOrder: true);

    // TP-84: the iff rules, judged against the definition rather than the table above.
    [Fact]
    public void Each_tool_follows_its_rule_for_every_role()
    {
        foreach (var role in RoleTools.Roles(Definition))
        {
            var tools = RoleTools.For(Definition, role);
            var stages = Definition.Types.Where(t => t.Stages.Any(s => s.Role == role)).ToList();
            var transitions = Definition.Types.SelectMany(t => t.Transitions).Where(t => t.Roles.Contains(role)).ToList();
            var answers = transitions.Any(t => t.Trigger == WorkflowTriggers.Answer);

            tools.Contains(ClaimNext).ShouldBe(stages.Count > 0, role.Value);
            tools.Contains(Submit).ShouldBe(transitions.Any(t => t.Trigger != WorkflowTriggers.Ask && t.Trigger != WorkflowTriggers.Answer), role.Value);
            tools.Contains(CheckFileScope).ShouldBe(stages.Any(t => t.HasFileScope), role.Value);
            tools.Contains(OpenWorktree).ShouldBe(stages.Any(t => t.HasFileScope), role.Value);
            tools.Contains(AnswerDecision).ShouldBe(answers, role.Value);
            tools.Contains(Assign).ShouldBe(answers, role.Value);
            tools.Contains(RaiseFlag).ShouldBe(!answers, role.Value);
            tools.Contains(AskDecision).ShouldBe(!answers, role.Value);
            ToolNames.Read.ShouldBeSubsetOf(tools);
        }
    }

    [Theory]
    [InlineData("rollup")]
    [InlineData("nobody")]
    public void Rollup_and_undeclared_roles_get_no_tools(string role) =>
        RoleTools.For(Definition, new RoleName(role)).ShouldBeEmpty();

    [Fact]
    public void Rollup_is_never_a_session_role() =>
        RoleTools.Roles(Definition).ShouldNotContain(WorkflowRoles.Rollup);

    // TP-88
    [Theory]
    [InlineData(null, "dev-1", "rejected:role")]
    [InlineData(" ", "dev-1", "rejected:role")]
    [InlineData("nobody", "dev-1", "role-denied:nobody")]
    [InlineData("rollup", "dev-1", "role-denied:rollup")]
    [InlineData("dev", null, "rejected:actor")]
    [InlineData("dev", "", "rejected:actor")]
    [InlineData(null, null, "rejected:role|rejected:actor")]
    [InlineData("dev", "dev 1", "rejected:actor")]
    [InlineData("dev", "dev-1\nstatus: done", "rejected:actor")]
    [InlineData("dev", "[[AW-US-1]]", "rejected:actor")]
    [InlineData("dev", "../x", "rejected:actor")]
    [InlineData("dev", "ünïcode", "rejected:actor")]
    [InlineData("dev", "a123456789a123456789a123456789a123456789a123456789a123456789abcde", "rejected:actor")]
    public void Session_without_a_known_role_and_an_actor_does_not_start(string? role, string? actor, string expected) =>
        AgentWorkflow.Application.Session.Start(Definition, role, actor).ShouldBeOfType<Outcome<Actor>.Failed>()
            .Violations.Select(v => $"{v.Code}:{v.Target}").ShouldBe(expected.Split('|'));

    // Actor ids become lease owners written into notes, so only a plain token is accepted.
    [Theory]
    [InlineData("dev-1")]
    [InlineData("James.W_2")]
    [InlineData("a123456789a123456789a123456789a123456789a123456789a123456789abcd")]
    public void Session_with_a_declared_role_and_actor_starts(string actor) =>
        AgentWorkflow.Application.Session.Start(Definition, "dev", actor).ShouldBeOfType<Outcome<Actor>.Ok>().Value
            .ShouldBe(new Actor(new ActorId(actor), new RoleName("dev")));
}
