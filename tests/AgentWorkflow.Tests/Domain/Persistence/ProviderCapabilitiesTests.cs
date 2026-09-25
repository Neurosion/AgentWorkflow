using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Persistence;

public class ProviderCapabilitiesTests
{
    private static readonly QueryFeature[] SingleHop =
        [QueryFeature.Equality, QueryFeature.Membership, QueryFeature.TagContains, QueryFeature.Relation, QueryFeature.SectionMatch];

    private static readonly ProviderCapabilities StatusAndTags = new(["status", "tags", "depends-on"], SingleHop);

    [Fact]
    public void Supported_spec_has_no_violations() =>
        StatusAndTags.Check(new And<WorkItem>(
                new FieldEquals<WorkItem>(WorkItemFields.Status, "backlog"),
                new TagContains("mcp"),
                new RelationTo(RelationKind.DependsOn, new WorkItemId("X-1"))))
            .ShouldBeEmpty();

    [Fact]
    public void One_not_supported_per_unsupported_field_recursing_into_Not_and_Or()
    {
        var spec = new And<WorkItem>(
            new FieldEquals<WorkItem>(WorkItemFields.Status, "backlog"),
            new Not<WorkItem>(new FieldEquals<WorkItem>(WorkItemFields.Owner, "dev-1")),
            new Or<WorkItem>(
                new FieldIn<WorkItem>(WorkItemFields.Owner, ["dev-2"]),
                new Not<WorkItem>(new SectionMatches(new SectionName("Test Plan"), "TP"))));

        var violations = StatusAndTags.Check(spec);

        violations.Select(v => (v.Code, v.Target)).ShouldBe(
            [(ViolationCode.NotSupported, "owner"), (ViolationCode.NotSupported, "Test Plan")],
            ignoreOrder: true);
    }

    [Fact]
    public void Multi_hop_RelationTo_is_not_supported()
    {
        var violations = StatusAndTags.Check(new RelationTo(RelationKind.DependsOn, new WorkItemId("X-1"), hops: 2));

        violations.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            v => v.Code.ShouldBe(ViolationCode.NotSupported),
            v => v.Target.ShouldBe("depends-on"));
    }

    [Fact]
    public void Multi_hop_RelationTo_is_allowed_when_declared() =>
        new ProviderCapabilities(["depends-on"], [QueryFeature.Relation, QueryFeature.MultiHopRelation])
            .Check(new RelationTo(RelationKind.DependsOn, new WorkItemId("X-1"), hops: 3))
            .ShouldBeEmpty();

    [Fact]
    public void Aggregation_is_not_supported() =>
        StatusAndTags.Check(new Not<WorkItem>(new CountAtLeast("status")))
            .ShouldHaveSingleItem()
            .ShouldSatisfyAllConditions(
                v => v.Code.ShouldBe(ViolationCode.NotSupported),
                v => v.Target.ShouldBe("status"));

    [Fact]
    public void Unsupported_feature_on_supported_field_is_not_supported() =>
        new ProviderCapabilities(["status"], [QueryFeature.Equality])
            .Check(new FieldIn<WorkItem>(WorkItemFields.Status, ["backlog"]))
            .ShouldHaveSingleItem()
            .Target.ShouldBe("status");

    // Stands in for a cross-item aggregation node; no provider in scope evaluates one.
    private sealed record CountAtLeast(string Field) : ISpecification<WorkItem>
    {
        public IEnumerable<QueryTerm> Terms => [new(Field, QueryFeature.Aggregation)];

        public bool IsSatisfiedBy(WorkItem candidate) => throw new NotSupportedException();
    }
}
