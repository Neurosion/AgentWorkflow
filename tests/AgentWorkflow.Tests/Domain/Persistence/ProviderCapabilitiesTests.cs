using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Persistence;

public class ProviderCapabilitiesTests
{
    private static readonly ProviderCapabilities StatusAndTags = new(
    [
        QueryTerm.OnField("status", QueryFeature.Equality),
        QueryTerm.OnField("tags", QueryFeature.TagContains),
        QueryTerm.OnRelation(RelationKind.DependsOn, QueryFeature.Relation),
    ]);

    [Fact]
    public void Supported_spec_has_no_violations() =>
        StatusAndTags.Check(new And<WorkItem>(
                new FieldEquals<WorkItem>(WorkItemFields.Status, "backlog"),
                new TagContains("mcp"),
                new RelationTo(RelationKind.DependsOn, new WorkItemId("X-1"))))
            .ShouldBeEmpty();

    [Fact]
    public void One_not_supported_per_unsupported_target_recursing_into_Not_and_Or()
    {
        var spec = new And<WorkItem>(
            new FieldEquals<WorkItem>(WorkItemFields.Status, "backlog"),
            new Not<WorkItem>(new FieldEquals<WorkItem>(WorkItemFields.Owner, "dev-1")),
            new Or<WorkItem>(
                new FieldIn<WorkItem>(WorkItemFields.Owner, ["dev-2"]),
                new Not<WorkItem>(SectionMatchesTests.Valid("Test Plan", "TP"))));

        var violations = StatusAndTags.Check(spec);

        violations.Select(v => (v.Code, v.Target)).ShouldBe(
            [(ViolationCode.NotSupported, "field:owner"), (ViolationCode.NotSupported, "section:Test Plan")],
            ignoreOrder: true);
    }

    [Fact]
    public void Multi_hop_RelationTo_is_not_supported()
    {
        var violations = StatusAndTags.Check(new RelationTo(RelationKind.DependsOn, new WorkItemId("X-1"), hops: 2));

        violations.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            v => v.Code.ShouldBe(ViolationCode.NotSupported),
            v => v.Target.ShouldBe("relation:depends-on"));
    }

    [Fact]
    public void Multi_hop_RelationTo_is_allowed_when_declared() =>
        new ProviderCapabilities(
            [
                QueryTerm.OnRelation(RelationKind.DependsOn, QueryFeature.Relation),
                QueryTerm.OnRelation(RelationKind.DependsOn, QueryFeature.MultiHopRelation),
            ])
            .Check(new RelationTo(RelationKind.DependsOn, new WorkItemId("X-1"), hops: 3))
            .ShouldBeEmpty();

    [Fact]
    public void Aggregation_is_not_supported() =>
        StatusAndTags.Check(new Not<WorkItem>(new CountAtLeast("status")))
            .ShouldHaveSingleItem()
            .ShouldSatisfyAllConditions(
                v => v.Code.ShouldBe(ViolationCode.NotSupported),
                v => v.Target.ShouldBe("field:status"));

    [Fact]
    public void Unsupported_feature_on_supported_field_is_not_supported() =>
        StatusAndTags.Check(new FieldIn<WorkItem>(WorkItemFields.Status, ["backlog"]))
            .ShouldHaveSingleItem()
            .Target.ShouldBe("field:status");

    // Fields x features would accept this: tags and equality are each declared, but not together.
    [Fact]
    public void Feature_declared_only_for_another_field_is_not_supported() =>
        StatusAndTags.Check(new FieldEquals<WorkItem>(WorkItemFields.Tags, "mcp"))
            .ShouldHaveSingleItem()
            .Target.ShouldBe("field:tags");

    [Theory]
    [InlineData("parent")]
    [InlineData("child")]
    public void Hierarchy_RelationTo_is_not_supported(string kind) =>
        StatusAndTags.Check(new RelationTo(new RelationKind(kind), new WorkItemId("X-1")))
            .ShouldHaveSingleItem()
            .ShouldSatisfyAllConditions(
                v => v.Code.ShouldBe(ViolationCode.NotSupported),
                v => v.Target.ShouldBe($"relation:{kind}"));

    // The hierarchy is the parent field; a store can't answer it as an edge, so it can't declare it either.
    [Theory]
    [InlineData("parent")]
    [InlineData("child")]
    public void Hierarchy_relation_cannot_be_declared_supported(string kind) =>
        Should.Throw<ArgumentException>(() =>
            new ProviderCapabilities([QueryTerm.OnRelation(new RelationKind(kind), QueryFeature.Relation)]));

    [Theory]
    [InlineData("type")]
    [InlineData("parent")]
    public void Type_and_parent_fields_are_checked_like_any_field(string field) =>
        new ProviderCapabilities([QueryTerm.OnField(field, QueryFeature.Equality)])
            .Check(new FieldEquals<WorkItem>(WorkItemFields.All.Single(f => f.Name == field), "x"))
            .ShouldBeEmpty();

    [Fact]
    public void Section_named_like_a_supported_field_is_not_supported() =>
        new ProviderCapabilities(
            [
                QueryTerm.OnField("status", QueryFeature.SectionMatch),
                QueryTerm.OnRelation(new RelationKind("status"), QueryFeature.SectionMatch),
            ])
            .Check(SectionMatchesTests.Valid("status", "x"))
            .ShouldHaveSingleItem()
            .Target.ShouldBe("section:status");

    [Fact]
    public void Relation_kind_named_like_a_supported_field_is_not_supported() =>
        new ProviderCapabilities([QueryTerm.OnField("status", QueryFeature.Relation)])
            .Check(new RelationTo(new RelationKind("status"), new WorkItemId("X-1")))
            .ShouldHaveSingleItem()
            .Target.ShouldBe("relation:status");

    // Stands in for a cross-item aggregation node; no provider in scope evaluates one.
    private sealed record CountAtLeast(string Field) : ISpecification<WorkItem>
    {
        public IEnumerable<QueryTerm> Terms => [QueryTerm.OnField(Field, QueryFeature.Aggregation)];

        public bool IsSatisfiedBy(WorkItem candidate) => throw new NotSupportedException();
    }
}
