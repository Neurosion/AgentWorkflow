using System.Reflection;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Domain;

// TP-221: every type is a definition entry, so Domain names no type and keeps no embedded-task model.
public class DeletedModelTests
{
    private static readonly Assembly Domain = typeof(WorkflowDefinition).Assembly;

    [Theory]
    [InlineData("TaskStates")]
    [InlineData("TaskSettings")]
    [InlineData("WorkUnit")]
    [InlineData("PipelineTask")]
    [InlineData("Flag")]
    [InlineData("TaskDependency")]
    [InlineData("TaskId")]
    [InlineData("TaskReadiness")]
    [InlineData("AllTasksAtGuard")]
    public void Deleted_type_is_absent(string name) =>
        Domain.GetTypes().ShouldNotContain(t => t.Name == name);

    [Theory]
    [InlineData(typeof(TransitionRecord))]
    [InlineData(typeof(Activity))]
    public void Records_carry_no_task(Type type) =>
        type.GetProperty("Task").ShouldBeNull();

    [Fact]
    public void Domain_sources_name_no_item_type()
    {
        string[] literals = ["\"task\"", "\"finding\"", "\"flag\""];

        SourceTree.CSharpFiles("AgentWorkflow.Domain")
            .Where(f => literals.Any(File.ReadAllText(f).Contains))
            .ShouldBeEmpty();
    }
}
