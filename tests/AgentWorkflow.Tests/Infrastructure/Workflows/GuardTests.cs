using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Infrastructure.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Sample;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

public class GuardTests
{
    private static readonly IGuardResolver Guards = WorkflowYaml.Sample.Guards;
    private static readonly GuardRef BacklogSchema = new(OutputSchemaGuard.GuardName, ["schemas/story-backlog.json"]);

    // TP-53
    [Fact]
    public void Invalid_output_reports_every_schema_error()
    {
        var violations = Check(BacklogSchema, """{"description": 1, "use-cases": "u", "extra": true}""");

        violations.ShouldAllBe(v => v.Code == ViolationCode.SchemaInvalid);
        violations.Select(v => v.Target).ShouldBe(["", "/description", "/extra"], ignoreOrder: true);
        violations.ShouldContain(v => v.Message.Contains("acceptance-criteria"));
    }

    // TP-53
    [Fact]
    public void Valid_output_passes() =>
        Check(BacklogSchema, """{"description": "d", "use-cases": "u", "acceptance-criteria": "a"}""").ShouldBeEmpty();

    [Fact]
    public void Domain_guards_resolve_by_name_with_their_args()
    {
        Guards.Resolve(new(SectionsPresentGuard.GuardName, ["Description"])).ShouldBeOfType<SectionsPresentGuard>();
        Guards.Resolve(new(FieldsPresentGuard.GuardName, ["note"])).ShouldBeOfType<FieldsPresentGuard>();
        Guards.Resolve(new(NoUnresolvedGuard.GuardName, ["decision.answered"])).ShouldBeOfType<NoUnresolvedGuard>();
    }

    [Theory]
    [InlineData("no-such-guard", "x")]
    [InlineData(OutputSchemaGuard.GuardName, "schemas/unloaded.json")]
    public void Unknown_guard_or_unloaded_schema_throws(string name, string arg) =>
        Should.Throw<InvalidOperationException>(() => Guards.Resolve(new(name, [arg])));

    private static IReadOnlyList<Violation> Check(GuardRef guard, string output)
    {
        var story = Item("S", new ItemTypeName("story"), new StateName("backlog"));
        var transition = WorkflowYaml.TypeOf("story").Transitions.First(t => t.From == story.State);
        var context = new GuardContext(WorkflowYaml.Definition, Ctx(story), HumanActor, transition, StageOutput.Parse(output), Now);
        return Guards.Resolve(guard).Check(context);
    }
}
