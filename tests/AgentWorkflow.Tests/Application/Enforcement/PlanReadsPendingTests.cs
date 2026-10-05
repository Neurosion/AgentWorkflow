using AgentWorkflow.Application.Enforcement.Submitting;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Application.Enforcement;

// Keyed drafts have no stored item: PlanReads answers their placeholder ids so LinkRules covers keyed links unchanged.
public class PlanReadsPendingTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private const string Tree = """
        id: Keyed
        flag-type: flag
        roles: [dev]
        actions:
          claim: {roles: dev}
        types:
          job:
            id-suffix: J
            initial: open
            states:
              open:
                actions:
                  claim: {to: working}
              working: {kind: terminal, satisfies-dependencies: true}
          decision:
            id-suffix: D
            initial: pending
            states:
              pending:
                actions:
                  answer: {roles: dev, to: answered}
              answered: {kind: terminal, satisfies-dependencies: true}
          flag:
            id-suffix: F
            initial: open
            states:
              open:
                actions:
                  resolve: {roles: dev, to: closed}
              closed: {kind: terminal}
        links:
          - {name: needs, sources: [job], targets: [job], cardinality: many, cycles: false, inverse: needed-by}
          - {name: owns, sources: [job], targets: [job], cardinality: one, cycles: true, inverse: owned-by}
        children:
          - {parent: "*", child: flag}
        """;

    private static readonly WorkflowDefinition Def = WorkflowYaml.Loaded(WorkflowYaml.Parse(Tree)).Definition;
    private static readonly ItemTypeName Job = new("job");
    private static readonly ItemTypeName Decision = new("decision");
    private static readonly RelationKind Needs = new("needs");
    private static readonly RelationKind Owns = new("owns");

    private static WorkItemId Ph(string key) => EntryKeys.Placeholder(key);

    private static ChildDraft Draft(string key, ItemTypeName? type = null, params (RelationKind Kind, WorkItemId Target)[] links) =>
        new(type ?? Job, $"Title {key}", new("open"), new("S"), new(new("op-1"), new("architecting")), FileScope.Empty,
            links.Select(l => new Relation(l.Kind, l.Target)), [], key);

    // Mirrors the applier: a keyed entry's planned link has the entry's own placeholder as source.
    private static PlannedLink Link(string path, RelationKind kind, string fromKey, WorkItemId target, ItemTypeName? sourceType = null) =>
        new(path, kind, target, sourceType ?? Job, Ph(fromKey));

    private static Task<IReadOnlyList<Violation>> Check(PlanReads reads, params PlannedLink[] links) =>
        LinkRules.CheckAsync(Def, reads, links, Ct);

    private static PlanReads Reads(params ChildDraft[] drafts) => new(new FakeVault().Reader(), drafts);

    [Fact]
    public async Task Placeholder_of_a_pending_draft_reads_as_that_draft()
    {
        var item = await Reads(Draft("a", Decision)).GetAsync(Ph("a"), Ct);

        item.ShouldNotBeNull().Type.ShouldBe(Decision);
        item.Id.ShouldBe(Ph("a"));
    }

    // TC15
    [Fact]
    public async Task Placeholder_without_a_draft_reads_as_missing_and_never_reaches_the_store()
    {
        var reader = Substitute.For<IWorkItemReader>();

        (await new PlanReads(reader, [Draft("a")]).GetAsync(Ph("nope"), Ct)).ShouldBeNull();

        await reader.DidNotReceiveWithAnyArgs().GetAsync(default!, Ct);
    }

    [Fact]
    public async Task Draft_without_a_key_is_not_readable_and_real_ids_still_come_from_the_store()
    {
        var vault = new FakeVault().Add("J9", Notes.Typed("job", "open"));
        var keyless = new ChildDraft(Job, "t", new("open"), new("S"), new(new("op-1"), new("x")), FileScope.Empty, [], []);
        var reads = new PlanReads(vault.Reader(), [keyless, keyless, Draft("a")]);

        (await reads.GetAsync(new("J9"), Ct)).ShouldNotBeNull().Id.Value.ShouldBe("J9");
        (await reads.GetAsync(new("J8"), Ct)).ShouldBeNull();
    }

    // TC12
    [Fact]
    public async Task Keyed_link_to_a_type_the_link_does_not_allow_is_refused()
    {
        var violations = await Check(Reads(Draft("a"), Draft("d", Decision)), Link("items[0].needs", Needs, "a", Ph("d")));

        violations.ShouldHaveSingleItem().Message.ShouldContain("'decision'");
    }

    // TC12
    [Fact]
    public async Task Keyed_links_to_two_targets_of_a_single_target_link_are_refused()
    {
        var violations = await Check(
            Reads(Draft("a"), Draft("b"), Draft("c")),
            Link("items[0].owns", Owns, "a", Ph("b")), Link("items[0].owns", Owns, "a", Ph("c")));

        violations.ShouldHaveSingleItem().Message.ShouldContain("'owns'");
    }

    [Fact]
    public async Task Keyed_link_to_a_valid_target_is_accepted()
    {
        (await Check(Reads(Draft("a"), Draft("b")), Link("items[0].needs", Needs, "a", Ph("b")))).ShouldBeEmpty();
    }

    // TC18
    [Fact]
    public async Task Two_keyed_entries_linking_each_other_close_a_cycle()
    {
        var violations = await Check(
            Reads(Draft("a", Job, (Needs, Ph("b"))), Draft("b", Job, (Needs, Ph("a")))),
            Link("items[0].needs", Needs, "a", Ph("b")), Link("items[1].needs", Needs, "b", Ph("a")));

        violations.ShouldNotBeEmpty();
        violations.ShouldAllBe(v => v.Message.Contains("cycle"));
    }

    // TC18
    [Fact]
    public async Task Three_keyed_entries_in_a_ring_close_a_cycle()
    {
        var violations = await Check(
            Reads(Draft("a", Job, (Needs, Ph("b"))), Draft("b", Job, (Needs, Ph("c"))), Draft("c", Job, (Needs, Ph("a")))),
            Link("items[0].needs", Needs, "a", Ph("b")), Link("items[1].needs", Needs, "b", Ph("c")), Link("items[2].needs", Needs, "c", Ph("a")));

        violations.ShouldNotBeEmpty();
        violations.ShouldAllBe(v => v.Message.Contains("cycle"));
    }

    // TC19
    [Fact]
    public async Task Keyed_entry_linking_to_itself_is_a_cycle()
    {
        var violations = await Check(Reads(Draft("a", Job, (Needs, Ph("a")))), Link("items[0].needs", Needs, "a", Ph("a")));

        violations.ShouldHaveSingleItem().Message.ShouldContain("cycle");
    }

    [Fact]
    public async Task Chain_of_keyed_entries_without_a_loop_is_accepted()
    {
        var violations = await Check(
            Reads(Draft("a", Job, (Needs, Ph("b"))), Draft("b", Job, (Needs, Ph("c"))), Draft("c")),
            Link("items[0].needs", Needs, "a", Ph("b")), Link("items[1].needs", Needs, "b", Ph("c")));

        violations.ShouldBeEmpty();
    }
}
