using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Domain.WorkItems;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Persistence;

public class PortShapeTests
{
    [Fact]
    public async Task Work_item_reader_narrows_generic_reader_and_projects_sections()
    {
        var id = new WorkItemId("AGENTWF-US-001");
        var sections = new[] { new SectionName("Test Plan") };
        var reader = Substitute.For<IWorkItemReader>();
        IReadOnlyDictionary<SectionName, string> projected = new Dictionary<SectionName, string> { [sections[0]] = "- TP-45" };
        reader.GetSectionsAsync(id, sections, TestContext.Current.CancellationToken)
            .Returns(new Versioned<IReadOnlyDictionary<SectionName, string>>(projected, new ConcurrencyToken("v1")));

        IReader<WorkItemId, WorkItem> generic = reader;
        var result = await reader.GetSectionsAsync(id, sections, TestContext.Current.CancellationToken);

        generic.ShouldNotBeNull();
        result.ShouldNotBeNull().Value[sections[0]].ShouldBe("- TP-45");
    }

    [Fact]
    public async Task Writer_returns_new_token_or_violation()
    {
        var writer = Substitute.For<IWriter<WorkItemId, WorkItem>>();
        var item = new WorkItem(new WorkItemId("X-1"), "t", new StateName("backlog"));
        var stale = new ConcurrencyToken("v0");
        writer.SaveAsync(item, stale, Arg.Any<CancellationToken>())
            .Returns(Outcome.Fail<ConcurrencyToken>(new Violation(ViolationCode.PreconditionFailed, "stale", "X-1")));

        var outcome = await writer.SaveAsync(item, stale, TestContext.Current.CancellationToken);

        outcome.ShouldBeOfType<Outcome<ConcurrencyToken>.Failed>().Violations.Single().Code.ShouldBe(ViolationCode.PreconditionFailed);
    }

    [Fact]
    public void Workflow_definitions_have_a_reader_port() =>
        Substitute.For<IReader<WorkflowId, WorkflowDefinition>>().ShouldNotBeNull();
}
