using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Kanban;

namespace AgentWorkflow.Tests.Domain.Policy;

public class GuardTests
{
    private static GuardContext Context(WorkItem item, StageOutput? output = null)
    {
        var def = Definition();
        return new(def, new ItemContext(item), DevActor, Value(def.TypeOf(Story)).Transitions[0], output ?? StageOutput.Empty, Now);
    }

    // TP-40
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n\t")]
    public void Sections_present_fails_missing_or_blank(string? content)
    {
        var sections = content is null ? [] : new KeyValuePair<SectionName, string>[] { new(Design, content) };
        var item = Item(Architected, sections: [.. sections, new(new SectionName("Other"), "x")]);

        var v = new SectionsPresentGuard([Design]).Check(Context(item)).ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.GuardFailed);
        v.Target.ShouldBe("Design");
    }

    [Fact]
    public void Sections_present_passes_with_content()
    {
        var item = Item(Architected, sections: [new(Design, "the design")]);

        new SectionsPresentGuard([Design]).Check(Context(item)).ShouldBeEmpty();
    }

    private static Activity Open(string kind, string? @ref = null) =>
        new(new ActivityKind(kind), new ActivityOutcome("x"), null, DevActor.Id, Now.AddHours(-1), Ref: @ref is null ? null : new ActivityRef(@ref));

    [Fact]
    public void No_unresolved_fails_for_each_open_record_of_a_listed_kind()
    {
        var item = Item(Architected, activities: [Open("a", "A1"), Open("b"), Open("a", "A2") with { ResolvedAt = Now }, Open("a", "A3")]);

        var violations = new NoUnresolvedGuard([new ActivityKind("a")]).Check(Context(item));

        violations.Select(v => (v.Code, v.Target)).ShouldBe([(ViolationCode.GuardFailed, "A1"), (ViolationCode.GuardFailed, "A3")]);
    }

    [Fact]
    public void No_unresolved_without_kinds_covers_every_kind()
    {
        new NoUnresolvedGuard([]).Check(Context(Item(Architected, activities: [Open("b")]))).ShouldHaveSingleItem();
    }

    [Fact]
    public void No_unresolved_passes_when_everything_listed_is_resolved()
    {
        new NoUnresolvedGuard([new ActivityKind("a")]).Check(Context(Item(Architected, activities: [Open("b"), Open("a") with { ResolvedAt = Now }]))).ShouldBeEmpty();
    }

    // TP-40
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"summary":null}""")]
    [InlineData("""{"summary":""}""")]
    [InlineData("""{"summary":"   "}""")]
    [InlineData("""{"summary":[]}""")]
    [InlineData("""{"summary":{}}""")]
    public void Fields_present_fails_missing_or_empty(string json)
    {
        var v = new FieldsPresentGuard(["summary"]).Check(Context(Item(Architected), Output(json))).ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.GuardFailed);
        v.Target.ShouldBe("summary");
    }

    [Theory]
    [InlineData("""{"summary":"done"}""")]
    [InlineData("""{"summary":["x"]}""")]
    [InlineData("""{"summary":0}""")]
    [InlineData("""{"summary":false}""")]
    public void Fields_present_passes_with_value(string json)
    {
        new FieldsPresentGuard(["summary"]).Check(Context(Item(Architected), Output(json))).ShouldBeEmpty();
    }

    [Fact]
    public void Guard_names_match_definition_vocabulary()
    {
        new SectionsPresentGuard([]).Name.ShouldBe("sections-present");
        new FieldsPresentGuard([]).Name.ShouldBe("fields-present");
    }

    [Fact]
    public void Non_object_output_is_schema_invalid()
    {
        var element = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>("[1]");

        Failures(StageOutput.Create(element)).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.SchemaInvalid);
        Should.Throw<ArgumentException>(() => StageOutput.Parse("[1]"));
    }

    private static WorkItem Entered(int times) =>
        Item(InReview, transitions: Enumerable.Range(0, times).Select(_ => Moved(Backlog, InReview)));

    [Theory]
    [InlineData(0, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    public void Max_entries_passes_only_below_the_cap(int entered, bool passes) =>
        (new EntriesGuard(InReview, 3, cap: true).Check(Context(Entered(entered))).Count == 0).ShouldBe(passes);

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(5, true)]
    public void Min_entries_passes_only_at_or_above_the_count(int entered, bool passes) =>
        (new EntriesGuard(InReview, 3, cap: false).Check(Context(Entered(entered))).Count == 0).ShouldBe(passes);

    [Fact]
    public void Entries_count_only_the_named_state()
    {
        var item = Item(InReview, transitions: [Moved(Backlog, Architected), Moved(Architected, Backlog), Moved(Backlog, InReview)]);

        new EntriesGuard(InReview, 2, cap: true).Check(Context(item)).ShouldBeEmpty();
    }
}
