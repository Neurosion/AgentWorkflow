using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

public class ResolveLoadingTests
{
    private static IReadOnlyList<ResolveRule> Resolves(string resolves) =>
        Loaded(Parse(Mutate(Minimal, "finish: {roles: dev, to: done}", $"finish: {{roles: dev, to: done, output: {{resolves: {resolves}}}}}")))
            .Definition.TypeOf(new ItemTypeName("story")).ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value
            .Transitions.Single(t => t.Trigger == new TriggerName("finish")).Output.Resolves;

    [Fact]
    public void A_bare_kind_resolves_in_bulk() =>
        Resolves("review-pass").ShouldBe([new ResolveRule(new ActivityKind("review-pass"))]);

    [Fact]
    public void A_list_of_bare_kinds_resolves_each_in_bulk() =>
        Resolves("[review-pass, build]").ShouldBe([new ResolveRule(new ActivityKind("review-pass")), new ResolveRule(new ActivityKind("build"))]);

    [Fact]
    public void A_kind_with_cite_each_must_be_cited_per_record() =>
        Resolves("[review-pass, {kind: decision.answered, cite: each}]")
            .ShouldBe([new ResolveRule(new ActivityKind("review-pass")), new ResolveRule(new ActivityKind("decision.answered"), CiteEach: true)]);
}
