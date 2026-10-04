using AgentWorkflow.Application;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using NSubstitute;

namespace AgentWorkflow.Tests.Application.Context;

internal static class Items
{
    public static readonly DateTimeOffset Now = new(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);

    public static WorkItem Item(
        string id,
        string type = "story",
        string state = "backlog",
        string? parent = null,
        IEnumerable<Relation>? relations = null,
        IEnumerable<(string Name, string Text)>? sections = null,
        IEnumerable<Activity>? activities = null,
        Lease? lease = null,
        string? assignee = null) =>
        new(
            new WorkItemId(id),
            new ItemTypeName(type),
            $"{type} {id}",
            new StateName(state),
            parent is null ? null : new WorkItemId(parent),
            relations: relations,
            sections: sections?.Select(s => KeyValuePair.Create(new SectionName(s.Name), s.Text)),
            activities: activities,
            lease: lease,
            assignee: assignee is null ? null : new RoleName(assignee));

    public static Relation DependsOn(string id) => new(RelationKind.DependsOn, new WorkItemId(id));

    public static IWorkflowRuntime Sample(HierarchyOptions? hierarchy = null)
    {
        var definition = WorkflowYaml.Definition;
        var policy = new WorkflowPolicy(WorkflowYaml.Sample.Guards, hierarchy);
        var runtime = Substitute.For<IWorkflowRuntime>();
        runtime.Definition.Returns(definition);
        runtime.Policy.Returns(policy);
        return runtime;
    }

    public static WorkflowDefinition Definition => WorkflowYaml.Definition;

    public static IActorContext ActorSession(string role, string actor = "actor-1")
    {
        var session = Substitute.For<IActorContext>();
        session.Actor.Returns(new Actor(new ActorId(actor), new RoleName(role)));
        return session;
    }
}
