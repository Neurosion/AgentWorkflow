using Shouldly;
namespace AgentWorkflow.Core.Tests;

// What the read tools take from a document: state contexts, link kinds with inverses, declared parts, the label and type names.
public sealed class DefinitionReadsTests
{
    private const string Yaml = """
        roles: [dev, qa]
        links:
          - {name: depends-on, inverse: required-by, sources: [task], targets: [task]}
        label: title
        parts:
          title: {type: string}
          estimate: {type: number}
          brief: {type: string, contentMediaType: text/plain, title: Brief}
          notes: {type: string, contentMediaType: text/plain, title: Notes}
          plan: {type: string, contentMediaType: text/plain, title: Plan}
          criteria: {type: string, contentMediaType: text/plain, title: Acceptance Criteria}

        types:
          story:
            initial: open
            states:
              open:
                context: {parts: [brief, notes]}
                actions:
                  finish: {roles: dev, to: done}
              done: {}
          task:
            initial: backlog
            states:
              backlog:
                context: {parent: criteria, parts: brief}
                as:
                  qa: {context: {parts: [plan]}}
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
              working:
                actions:
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {}
        """;

    private static ProductYamlLoader Loader()
    {
        var clock = new SystemClock();
        return new([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
            new LeaseCommands(clock), new HierarchyCommands(), new ActivityCriteriaCommands(clock)]);
    }

    private static DefinitionReads Reads(string yaml)
    {
        var r = Loader().LoadCombined(yaml);
        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        return r.Value!.Reads!;
    }

    [Fact]
    public void A_state_context_lists_its_parts_and_parent_parts_as_names_or_lists()
    {
        var reads = Reads(Yaml);

        reads.Stages["story"]["open"].Parts.ShouldBe(["brief", "notes"]);
        reads.Stages["story"]["open"].Parent.ShouldBeEmpty();
        reads.Stages["task"]["backlog"].Parent.ShouldBe(["criteria"]);
        reads.Stages["task"]["backlog"].Parts.ShouldBe(["brief"]);
    }

    [Fact]
    public void A_per_role_context_replaces_the_states_for_that_role_only()
    {
        var backlog = Reads(Yaml).Stages["task"]["backlog"];

        backlog.For("qa").Parts.ShouldBe(["plan"]);
        backlog.For("dev").Parts.ShouldBe(["brief"]);
    }

    [Fact]
    public void Every_state_has_an_entry_and_a_state_without_context_has_an_empty_one()
    {
        var reads = Reads(Yaml);

        reads.Stages["task"].Keys.ShouldBe(["backlog", "working", "done"], ignoreOrder: true);
        reads.Stages["task"]["working"].Parts.ShouldBeEmpty();
        reads.Types.ShouldBe(["story", "task"], ignoreOrder: true);
    }

    [Fact]
    public void Links_and_declared_parts_are_listed()
    {
        var reads = Reads(Yaml);

        reads.Links.ShouldBe([new LinkKind("depends-on", "required-by")]);
        reads.Fields.ShouldBe(["title", "estimate", "brief", "notes", "plan", "criteria"]);
        reads.Label.ShouldBe("title");
    }

    [Fact]
    public void An_unknown_context_key_is_refused_at_load()
    {
        var r = Loader().LoadCombined(Yaml.Replace("context: {parts: [brief, notes]}", "context: {pages: [brief]}"));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("unknown-key");
    }

    [Theory]
    [InlineData("context: {parts: [brief, Brief]}", "undeclared-part")]
    [InlineData("context: {parts: [brief], parent: [nope]}", "undeclared-part")]
    [InlineData("context: {sections: [brief]}", "unsupported")]
    public void A_context_names_declared_parts_only(string context, string code)
    {
        var r = Loader().LoadCombined(Yaml.Replace("context: {parts: [brief, notes]}", context));
        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe(code);
    }

    [Fact]
    public void Reads_give_the_label_every_inline_part_and_any_part_as_text()
    {
        var reads = Reads(Yaml);
        var item = new ItemSnapshot("S1", "open", new Dictionary<string, object?>
        {
            ["type"] = "story",
            ["title"] = "Ship",
            ["estimate"] = 3L,
            ["brief"] = "Do it",
            ["claimed-by"] = "x",
        }, 0);

        reads.LabelOf(item).ShouldBe("Ship");
        reads.Inline(item).ShouldBe(new Dictionary<string, object?> { ["title"] = "Ship", ["estimate"] = 3L });
        reads.Text(item, "brief").ShouldBe("Do it");
        reads.Text(item, "estimate").ShouldBe("3");
        reads.Text(item, "notes").ShouldBeNull();
        reads.Text(item, "claimed-by").ShouldBeNull();
        reads.Sections(item).ShouldBe([new KeyValuePair<string, string>("brief", "Do it")]);
    }

    [Fact]
    public void Sections_key_by_part_name_even_when_the_title_differs()
    {
        var reads = Reads(Yaml.Replace("brief: {type: string, contentMediaType: text/plain, title: Brief}", "brief: {type: string, contentMediaType: text/plain, title: Summary}"));
        var item = new ItemSnapshot("S1", "open", new Dictionary<string, object?> { ["type"] = "story", ["brief"] = "Do it" }, 0);

        reads.Sections(item).ShouldBe([new KeyValuePair<string, string>("brief", "Do it")]);
    }
}
