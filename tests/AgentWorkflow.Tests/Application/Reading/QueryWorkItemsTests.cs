using AgentWorkflow.Application;
using AgentWorkflow.Application.Reading;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;
using AgentWorkflow.Tests.Application.Context;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using NSubstitute;
using Shouldly;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Application.Reading;

public class QueryWorkItemsTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static readonly IWorkflowRuntime Workflow = Sample();

    private readonly InMemoryReader _reader = new InMemoryReader().Add(
        Item("S1"),
        Item("S1-T1", "task", parent: "S1"),
        Item("S1-T1-R1", "finding", "open", parent: "S1-T1"),
        Item("S2", state: "done"));

    private static Dictionary<string, string> Fields(params (string Key, string Value)[] pairs) => pairs.ToDictionary(p => p.Key, p => p.Value);

    private async Task<IReadOnlyList<WorkItemSummary>> Ok(WorkItemFilter filter) =>
        (await new QueryWorkItems(_reader, Workflow).RunAsync(filter, Ct)).ShouldBeOfType<Outcome<IReadOnlyList<WorkItemSummary>>.Ok>().Value;

    private async Task<IReadOnlyList<Violation>> Failed(WorkItemFilter filter) =>
        (await new QueryWorkItems(_reader, Workflow).RunAsync(filter, Ct)).ShouldBeOfType<Outcome<IReadOnlyList<WorkItemSummary>>.Failed>().Violations;

    [Fact]
    public async Task Declared_custom_fields_filter_in_memory_and_undeclared_ones_stay_unsupported()
    {
        var b = new AgentWorkflow.Tests.Domain.Workflows.DefinitionBuilder();
        var withField = AgentWorkflow.Domain.Workflows.WorkflowDefinition.Create(
            new("wf"), b.Types, b.FlagType, null, b.Children, b.Gates, b.Advances,
            fields: [new("team", AgentWorkflow.Domain.Workflows.FieldType.Text)]);
        var runtime = Substitute.For<IWorkflowRuntime>();
        runtime.Definition.Returns(((Outcome<AgentWorkflow.Domain.Workflows.WorkflowDefinition>.Ok)withField).Value);
        var tagged = Item("S3");
        tagged.SetField("team", new(AgentWorkflow.Domain.Workflows.FieldType.Text, "platform"));
        var reader = new InMemoryReader().Add(Item("S1"), tagged);

        var hits = (await new QueryWorkItems(reader, runtime).RunAsync(new(Fields(("team", "platform"))), Ct))
            .ShouldBeOfType<Outcome<IReadOnlyList<WorkItemSummary>>.Ok>().Value;

        hits.Select(i => i.Id).ShouldBe(["S3"]);
        (await Failed(new(Fields(("colour", "x"))))).ShouldHaveSingleItem().Target.ShouldBe("field:colour");
    }

    // TP-80
    [Theory]
    [InlineData("colour", "field:colour")]
    [InlineData("estimate", "field:estimate")]
    public async Task Unsupported_field_is_not_supported_with_a_prefixed_target_never_empty(string field, string target)
    {
        var violation = (await Failed(new(Fields((field, "x"), ("type", "task"))))).ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.NotSupported);
        violation.Target.ShouldBe(target);
    }

    // TP-80
    [Fact]
    public async Task Every_unsupported_target_is_named_at_once()
    {
        var violations = await Failed(new(Fields(("colour", "x")), Relations: Fields(("child", "S1")), Sections: Fields(("Plan", "x"))));

        violations.Select(v => v.Target).ShouldBe(["field:colour", "relation:child", "section:Plan"], ignoreOrder: true);
        violations.ShouldAllBe(v => v.Code == ViolationCode.NotSupported);
    }

    // TP-80
    [Fact]
    public async Task Type_and_parent_are_supported() =>
        (await Ok(new(Fields(("type", "task"), ("parent", "S1"))))).Select(i => i.Id).ShouldBe(["S1-T1"]);

    [Fact]
    public async Task Field_predicates_combine_as_and()
    {
        (await Ok(new(Fields(("type", "story"), ("status", "done"))))).Select(i => i.Id).ShouldBe(["S2"]);
    }

    [Theory]
    [InlineData("", "x")]
    [InlineData(" ", "x")]
    public async Task Blank_field_name_is_rejected(string name, string value) =>
        (await Failed(new(Fields((name, value))))).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);

    [Fact]
    public async Task Invalid_section_pattern_is_rejected() =>
        (await Failed(new(Sections: Fields(("Plan", "(?<=x)y"))))).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);

    [Fact]
    public async Task Empty_filter_is_rejected_rather_than_scanning_the_store() =>
        (await Failed(new())).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);

    // TP-283: against the Obsidian adapter, typed and legacy-embedded children alike.
    [Fact]
    public async Task Query_by_parent_returns_direct_children_with_type_and_no_grandchildren()
    {
        var vault = new FakeVault();
        vault.Legacy.TypeByIdPattern.Add(new TypeByIdPattern { Pattern = "-US-", Type = "story" });
        vault.Add("AW-US-1", """
                ---
                title: Legacy story
                status: in-progress
                ---
                # AW-US-1

                ## Tasks

                - **AW-US-1-T1**: Embedded. status: backlog
                """)
            .Add("AW-US-1-T2", Notes.Typed("task", "backlog", "parent: \"[[AW-US-1]]\""))
            .Add("AW-US-1-T2-R1", Notes.Typed("finding", "open", "parent: \"[[AW-US-1-T2]]\""))
            .Add("AW-US-1-R1", Notes.Typed("finding", "open", "parent: \"[[AW-US-1]]\""));

        var outcome = await new QueryWorkItems(vault.Reader(), Workflow).RunAsync(new(Fields(("parent", "AW-US-1"))), Ct);

        outcome.ShouldBeOfType<Outcome<IReadOnlyList<WorkItemSummary>>.Ok>().Value
            .Select(i => $"{i.Id}:{i.Type}").ShouldBe(["AW-US-1-T1:task", "AW-US-1-T2:task", "AW-US-1-R1:finding"], ignoreOrder: true);
    }
}
