using System.Reflection;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Persistence;

public class WriterContractTests
{
    [Fact]
    public void Save_accepts_no_expected_token_for_create()
    {
        var expected = typeof(IWriter<WorkItemId, WorkItem>)
            .GetMethod(nameof(IWriter<WorkItemId, WorkItem>.SaveAsync))!
            .GetParameters()
            .Single(p => p.Name == "expected");

        new NullabilityInfoContext().Create(expected).WriteState.ShouldBe(NullabilityState.Nullable);
    }
}
