using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Sample;

namespace AgentWorkflow.Tests.Domain.Policy;

// TC01, TC03, TC04, TC06, TC07, TC10, TC14, TC16, TC23, TC28, TC29, TC46
public class ItemsOutputTests
{
    private static readonly SectionName Summary = new("Summary");

    // The architect stage may file tasks and findings and write one section, so keyed parents and own-section markers can be exercised.
    private static readonly WorkflowDefinition Def = new Sample().Edit(Story, t => t with
    {
        Transitions =
        [
            .. t.Transitions.Select(x => x.From == Architected && x.Trigger == Submit
                ? x with
                {
                    Output = Output(
                        sections: new Dictionary<string, SectionName> { ["summary"] = Summary },
                        children: [TaskType, Finding]),
                }
                : x),
        ],
    }).Build();

    private static Outcome<SubmitPlan> Apply(ItemContext ctx, string json) =>
        OutputApplier.Apply(Def, ActionOf(Def, Story, Architected), ctx, StageOutput.Parse(json), ArchitectActor.Id, Op, Now);

    private static WorkItem ArchitectedStory() => StoryItem(Architected);

    private static WorkItem OwnTask(WorkItem story, StateName? state = null) =>
        Child(story, TaskType, state ?? Backlog, "T1", origin: new(new OperationId("op-0"), Architected));

    private static SubmitPlan Plan(string json, WorkItem? story = null, IEnumerable<WorkItem>? children = null) =>
        Value(Apply(Ctx(story ?? ArchitectedStory(), children: children), json));

    private static IReadOnlyList<Violation> Refused(string json, WorkItem? story = null, IEnumerable<WorkItem>? children = null)
    {
        story ??= ArchitectedStory();
        var violations = Failures(Apply(Ctx(story, children: children), json));
        story.PendingChanges.ShouldBeEmpty();
        return violations;
    }

    [Fact]
    public void Entries_of_different_types_become_drafts_of_their_stated_type()
    {
        var plan = Plan("""
            {"items": [
              {"key": "t", "type": "task", "title": "Build", "scope": ["src/**"], "depends-on": ["S-T9"], "sections": {"Description": "do it"}},
              {"type": "finding", "title": "Odd"}
            ]}
            """);

        plan.NewChildren.Select(d => (d.Key, d.Type, d.State, d.Title, d.Parent)).ShouldBe(
        [
            ("t", TaskType, Backlog, "Build", new WorkItemId("S")),
            ((string?)null, Finding, Open, "Odd", new WorkItemId("S")),
        ]);
        plan.NewChildren[0].Scope.ShouldBe(new FileScope(["src/**"]));
        plan.NewChildren[0].Relations.ShouldBe([new Relation(RelationKind.DependsOn, new WorkItemId("S-T9"))]);
        plan.NewChildren[0].Sections.ShouldBe([new KeyValuePair<SectionName, string>(new("Description"), "do it")]);
        plan.NewChildren[0].Origin.ShouldBe(new Origin(Op, Architected));
        plan.UpdatedChildren.ShouldBeEmpty();
    }

    [Fact]
    public void Pending_are_the_keyed_drafts_only()
    {
        var plan = Plan("""{"items": [{"key": "a", "type": "task", "title": "A"}, {"type": "task", "title": "B"}]}""");

        plan.Pending.Select(d => d.Key).ShouldBe(["a"]);
        plan.NewChildren.Count.ShouldBe(2);
    }

    [Fact]
    public void Empty_list_and_empty_link_list_are_a_no_op_and_accepted()
    {
        var empty = Plan("""{"items": []}""");
        var emptyLink = Plan("""{"items": [{"key": "a", "type": "task", "title": "A", "depends-on": []}]}""");

        empty.NewChildren.ShouldBeEmpty();
        empty.Links.ShouldBeEmpty();
        emptyLink.NewChildren.ShouldHaveSingleItem().Relations.ShouldBeEmpty();
    }

    [Fact]
    public void Items_part_needs_the_action_to_declare_children()
    {
        var story = StoryItem(Backlog);

        var violations = Failures(OutputApplier.Apply(Def, ActionOf(Def, Story, Backlog), Ctx(story), StageOutput.Parse("""{"items": []}"""), ArchitectActor.Id, Op, Now));

        violations.ShouldNotBeEmpty();
        violations.ShouldAllBe(v => v.Code == ViolationCode.SchemaInvalid && v.Target == "items");
    }

    [Fact]
    public void Items_must_be_a_list_of_objects()
    {
        Pairs(Refused("""{"items": {}}""")).ShouldBe([(ViolationCode.SchemaInvalid, "items")]);
        Pairs(Refused("""{"items": [3]}""")).ShouldBe([(ViolationCode.SchemaInvalid, "items[0]")]);
    }

    [Fact]
    public void Missing_title_refuses_naming_the_key_and_field()
    {
        var v = Refused("""{"items": [{"key": "a", "type": "task"}]}""").ShouldHaveSingleItem();

        v.Target.ShouldBe("items[0].title");
        v.Message.ShouldContain("'a'");
    }

    [Fact]
    public void Missing_type_refuses_naming_the_key()
    {
        var v = Refused("""{"items": [{"key": "a", "title": "x"}]}""").ShouldHaveSingleItem();

        v.Target.ShouldBe("items[0].type");
        v.Message.ShouldContain("'a'");
    }

    [Fact]
    public void Field_the_entry_does_not_allow_refuses_naming_key_and_field()
    {
        var v = Refused("""{"items": [{"key": "a", "type": "task", "title": "x", "bogus": 1}]}""").ShouldHaveSingleItem();

        v.Target.ShouldBe("items[0].bogus");
        v.Message.ShouldContain("'a'");
        v.Message.ShouldContain("'bogus'");
    }

    [Fact]
    public void Scope_on_a_type_without_file_scope_refuses_naming_the_key()
    {
        var v = Refused("""{"items": [{"key": "f", "type": "finding", "title": "x", "scope": ["src/**"]}]}""").ShouldHaveSingleItem();

        v.Target.ShouldBe("items[0].scope");
        v.Message.ShouldContain("'f'");
    }

    [Fact]
    public void Type_the_workflow_does_not_define_refuses_naming_the_key()
    {
        var v = Refused("""{"items": [{"key": "a", "type": "epic", "title": "x"}]}""").ShouldHaveSingleItem();

        v.Target.ShouldBe("items[0].type");
        v.Message.ShouldContain("'a'");
        v.Message.ShouldContain("'epic'");
    }

    [Fact]
    public void Defined_type_outside_the_actions_children_refuses_naming_the_key()
    {
        var story = ArchitectedStory();

        var v = Failures(OutputApplier.Apply(
                Definition, ActionOf(Story, Architected), Ctx(story),
                StageOutput.Parse("""{"items": [{"key": "a", "type": "finding", "title": "x"}]}"""), ArchitectActor.Id, Op, Now))
            .ShouldHaveSingleItem();

        v.Target.ShouldBe("items[0].type");
        v.Message.ShouldContain("'a'");
        v.Message.ShouldContain("[task]");
        story.PendingChanges.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("1a")]
    [InlineData("a b")]
    [InlineData("@a")]
    [InlineData("")]
    public void Invalid_key_is_refused(string key)
    {
        var violations = Refused($$"""{"items": [{"key": "{{key}}", "type": "task", "title": "x"}]}""");

        Pairs(violations).ShouldBe([(ViolationCode.SchemaInvalid, "items[0].key")]);
    }

    [Fact]
    public void Entry_with_a_key_parent_is_placed_under_that_entry()
    {
        var plan = Plan("""
            {"items": [
              {"key": "t", "type": "task", "title": "T"},
              {"key": "f", "type": "finding", "title": "F", "parent": "@t"}
            ]}
            """);

        plan.NewChildren.Select(d => d.Parent).ShouldBe([new WorkItemId("S"), EntryKeys.Placeholder("t")]);
    }

    [Fact]
    public void Parent_may_be_listed_after_its_child()
    {
        var plan = Plan("""
            {"items": [
              {"key": "f", "type": "finding", "title": "F", "parent": "@t"},
              {"key": "t", "type": "task", "title": "T"}
            ]}
            """);

        plan.NewChildren.Select(d => d.Parent).ShouldBe([EntryKeys.Placeholder("t"), new WorkItemId("S")]);
    }

    [Fact]
    public void Key_parent_that_cannot_hold_the_entry_type_refuses_naming_the_key()
    {
        var v = Refused("""
            {"items": [
              {"key": "t", "type": "task", "title": "T"},
              {"key": "u", "type": "task", "title": "U", "parent": "@t"}
            ]}
            """).ShouldHaveSingleItem();

        v.Target.ShouldBe("items[1].parent");
        v.Message.ShouldContain("'u'");
        v.Message.ShouldContain("'t'");
    }

    [Theory]
    [InlineData("""{"key": "a", "type": "task", "title": "x"}""")]
    [InlineData("""{"key": "a", "type": "task", "title": "x", "parent": "S"}""")]
    public void Parent_omitted_or_the_submitting_item_places_the_entry_under_it(string entry) =>
        Plan($$"""{"items": [{{entry}}]}""").NewChildren.ShouldHaveSingleItem().Parent.ShouldBe(new WorkItemId("S"));

    [Fact]
    public void Existing_item_other_than_the_submitting_one_is_refused_as_parent()
    {
        var v = Refused("""{"items": [{"key": "a", "type": "finding", "title": "x", "parent": "S-T1"}]}""").ShouldHaveSingleItem();

        v.Target.ShouldBe("items[0].parent");
        v.Message.ShouldContain("'a'");
        v.Message.ShouldContain("another existing item");
    }

    [Theory]
    [InlineData("@")]
    [InlineData("@@a")]
    [InlineData("@a ")]
    public void Malformed_parent_reference_is_refused(string parent)
    {
        var violations = Refused($$"""{"items": [{"key": "a", "type": "finding", "title": "x", "parent": "{{parent}}"}]}""");

        Pairs(violations).ShouldBe([(ViolationCode.SchemaInvalid, "items[0].parent")]);
    }

    [Fact]
    public void Parent_naming_an_unknown_key_refuses_naming_entry_and_field()
    {
        var v = Refused("""{"items": [{"key": "a", "type": "finding", "title": "x", "parent": "@nope"}]}""").ShouldHaveSingleItem();

        v.Target.ShouldBe("items[0].parent");
        v.Message.ShouldContain("'a'");
        v.Message.ShouldContain("'nope'");
    }

    [Fact]
    public void Link_naming_an_unknown_key_refuses_naming_entry_and_field()
    {
        var v = Refused("""{"items": [{"key": "a", "type": "task", "title": "x", "depends-on": ["S-T9", "@nope"]}]}""").ShouldHaveSingleItem();

        v.Target.ShouldBe("items[0].depends-on");
        v.Message.ShouldContain("'a'");
        v.Message.ShouldContain("'nope'");
    }

    [Fact]
    public void Link_by_key_is_stored_as_the_placeholder_and_planned_for_checking()
    {
        var plan = Plan("""
            {"items": [
              {"key": "a", "type": "task", "title": "A", "depends-on": ["@b", "S-T9"]},
              {"key": "b", "type": "task", "title": "B"}
            ]}
            """);

        plan.NewChildren[0].Relations.ShouldBe(
            [new Relation(RelationKind.DependsOn, EntryKeys.Placeholder("b")), new Relation(RelationKind.DependsOn, new WorkItemId("S-T9"))]);
        plan.Links.Select(l => (l.Path, l.Target, l.Source)).ShouldBe(
        [
            ("items[0].depends-on", EntryKeys.Placeholder("b"), (WorkItemId?)EntryKeys.Placeholder("a")),
            ("items[0].depends-on", new WorkItemId("S-T9"), (WorkItemId?)EntryKeys.Placeholder("a")),
        ]);
    }

    [Fact]
    public void Malformed_link_reference_is_refused()
    {
        var violations = Refused("""{"items": [{"key": "a", "type": "task", "title": "x", "depends-on": ["@1"]}]}""");

        Pairs(violations).ShouldBe([(ViolationCode.SchemaInvalid, "items[0].depends-on")]);
    }

    [Fact]
    public void Duplicate_key_refuses_naming_the_key()
    {
        var v = Refused("""
            {"items": [
              {"key": "a", "type": "task", "title": "A"},
              {"key": "a", "type": "task", "title": "B"}
            ]}
            """).ShouldHaveSingleItem();

        v.Target.ShouldBe("items[1].key");
        v.Message.ShouldContain("'a'");
    }

    [Fact]
    public void Entry_that_is_its_own_parent_is_a_cycle()
    {
        var violations = Refused("""{"items": [{"key": "a", "type": "task", "title": "x", "parent": "@a"}]}""");

        violations.Where(v => v.Message.Contains("cycle")).ShouldHaveSingleItem().Target.ShouldBe("items[0].parent");
    }

    [Fact]
    public void Parent_cycle_is_refused_once_naming_the_keys()
    {
        var violations = Refused("""
            {"items": [
              {"key": "a", "type": "finding", "title": "A", "parent": "@b"},
              {"key": "b", "type": "finding", "title": "B", "parent": "@a"}
            ]}
            """);

        violations.Where(v => v.Message.Contains("cycle")).ToList().ShouldHaveSingleItem().Message.ShouldContain("a -> b -> a");
    }

    [Fact]
    public void Unknown_marker_in_title_or_section_refuses_naming_entry_and_field()
    {
        var violations = Refused("""
            {"items": [{"key": "a", "type": "task", "title": "see {@missing}", "sections": {"Description": "and {@gone}"}}]}
            """);

        Pairs(violations).ShouldBe(
        [
            (ViolationCode.SchemaInvalid, "items[0].title"),
            (ViolationCode.SchemaInvalid, "items[0].sections.Description"),
        ]);
        violations.ShouldAllBe(v => v.Message.Contains("'a'"));
        violations[0].Message.ShouldContain("{@missing}");
        violations[1].Message.ShouldContain("{@gone}");
    }

    [Fact]
    public void Known_marker_and_escaped_marker_are_accepted_and_left_for_expansion()
    {
        var plan = Plan("""
            {"items": [
              {"key": "a", "type": "task", "title": "after {@b}", "sections": {"Description": "literal \\{@zzz}"}},
              {"key": "b", "type": "task", "title": "B"}
            ]}
            """);

        plan.NewChildren[0].Title.ShouldBe("after {@b}");
        plan.NewChildren[0].Sections.Single().Value.ShouldBe("literal \\{@zzz}");
    }

    [Fact]
    public void Unknown_marker_in_the_items_own_section_refuses()
    {
        var violations = Refused("""{"summary": "see {@nope}", "items": [{"key": "a", "type": "task", "title": "A"}]}""");

        Pairs(violations).ShouldBe([(ViolationCode.SchemaInvalid, "summary")]);
    }

    [Fact]
    public void Marker_in_the_items_own_section_naming_a_key_is_accepted_and_the_section_is_reported_written()
    {
        var plan = Plan("""{"summary": "made {@a}", "items": [{"key": "a", "type": "task", "title": "A"}]}""");

        plan.WrittenSections.ShouldBe([Summary]);
    }

    [Fact]
    public void Section_text_without_items_is_untouched_by_markers()
    {
        var story = ArchitectedStory();

        var plan = Plan("""{"summary": "keep {@anything}"}""", story);

        plan.WrittenSections.ShouldBe([Summary]);
        story.PendingChanges.ShouldBe([new WorkItemChange.SectionReplaced(Summary, "keep {@anything}")]);
    }

    [Fact]
    public void Entry_with_id_and_no_key_revises_the_existing_child_by_update_rules()
    {
        var story = ArchitectedStory();
        var own = OwnTask(story);

        var plan = Plan("""
            {"items": [{"type": "task", "id": "S-T1", "title": "Renamed", "scope": ["docs/**"], "depends-on": ["S-T2"], "sections": {"Description": "new"}}]}
            """, story, [own]);

        plan.NewChildren.ShouldBeEmpty();
        plan.UpdatedChildren.ShouldHaveSingleItem().ShouldBeSameAs(own);
        own.PendingChanges.ShouldBe(
        [
            new WorkItemChange.TitleSet("Renamed"),
            new WorkItemChange.ScopeSet(new FileScope(["docs/**"])),
            new WorkItemChange.RelationsReplaced(RelationKind.DependsOn, [new WorkItemId("S-T2")]),
            new WorkItemChange.SectionReplaced(new("Description"), "new"),
        ]);
    }

    [Fact]
    public void Revising_a_child_that_left_the_initial_state_is_rejected()
    {
        var story = ArchitectedStory();
        var own = OwnTask(story, InReview);

        var violations = Refused("""{"items": [{"type": "task", "id": "S-T1", "title": "x"}]}""", story, [own]);

        Pairs(violations).ShouldBe([(ViolationCode.Rejected, "S-T1")]);
        own.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void Revising_an_id_that_is_not_a_child_is_refused_instead_of_creating()
    {
        var violations = Refused("""{"items": [{"type": "task", "id": "S-T7", "title": "x"}]}""");

        Pairs(violations).ShouldBe([(ViolationCode.NotFound, "items[0].id")]);
    }

    [Fact]
    public void Entry_with_both_key_and_id_is_refused()
    {
        var story = ArchitectedStory();
        var own = OwnTask(story);

        var v = Refused("""{"items": [{"key": "a", "type": "task", "id": "S-T1", "title": "x"}]}""", story, [own]).ShouldHaveSingleItem();

        v.Target.ShouldBe("items[0]");
        v.Message.ShouldContain("'a'");
        own.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void Revised_entry_cannot_use_keys_or_markers_or_move()
    {
        var story = ArchitectedStory();
        var own = OwnTask(story);

        var violations = Refused("""
            {"items": [
              {"key": "a", "type": "task", "title": "A"},
              {"type": "task", "id": "S-T1", "title": "see {@a}", "depends-on": ["@a"], "parent": "@a"}
            ]}
            """, story, [own]);

        Pairs(violations).ShouldBe(
        [
            (ViolationCode.SchemaInvalid, "items[1].parent"),
            (ViolationCode.SchemaInvalid, "items[1].depends-on"),
            (ViolationCode.SchemaInvalid, "items[1].title"),
        ]);
        own.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void Revise_and_new_entries_mix_and_the_revised_child_is_not_a_draft()
    {
        var story = ArchitectedStory();
        var own = OwnTask(story);

        var plan = Plan("""
            {"items": [{"type": "task", "id": "S-T1", "title": "Renamed"}, {"key": "n", "type": "task", "title": "New"}]}
            """, story, [own]);

        plan.UpdatedChildren.ShouldHaveSingleItem().ShouldBeSameAs(own);
        plan.NewChildren.ShouldHaveSingleItem().Key.ShouldBe("n");
    }

    [Fact]
    public void Every_reason_in_every_entry_surfaces_at_once()
    {
        var violations = Refused("""
            {"items": [
              {"key": "a", "type": "task"},
              {"key": "a", "type": "epic", "title": "x"},
              {"key": "b", "type": "task", "title": "x", "depends-on": ["@zz"]}
            ]}
            """);

        Pairs(violations).ShouldBe(
        [
            (ViolationCode.SchemaInvalid, "items[1].type"),
            (ViolationCode.SchemaInvalid, "items[1].key"),
            (ViolationCode.SchemaInvalid, "items[0].title"),
            (ViolationCode.SchemaInvalid, "items[2].depends-on"),
        ],
            ignoreOrder: true);
    }

    [Fact]
    public void Children_map_and_items_list_can_both_be_given()
    {
        var plan = Plan("""
            {"children": {"task": [{"title": "Legacy"}]}, "items": [{"key": "a", "type": "task", "title": "Keyed"}]}
            """);

        plan.NewChildren.Select(d => (d.Key, d.Title)).ShouldBe([((string?)null, "Legacy"), ("a", "Keyed")]);
    }

    [Fact]
    public void Items_wire_keys_are_constants() =>
        new[] { OutputKeys.Items, OutputKeys.Key, OutputKeys.Type, OutputKeys.Parent }.ShouldBe(["items", "key", "type", "parent"]);

    [Fact]
    public void Items_is_a_known_output_key()
    {
        OutputApplier.KnownKeys(ActionOf(Def, Story, Architected)).ShouldContain("items");
        OutputApplier.KnownKeys(ActionOf(Def, Story, Backlog)).ShouldNotContain("items");
    }

    private static string Chain(int count) => "{\"items\": [" + string.Join(",", Enumerable.Range(0, count).Select(i =>
        i == 0
            ? "{\"key\": \"k0\", \"type\": \"task\", \"title\": \"T\"}"
            : $"{{\"key\": \"k{i}\", \"type\": \"task\", \"title\": \"T\", \"parent\": \"@k{i - 1}\"}}")) + "]}";

    private static IReadOnlyList<Violation> Limited(string json, int maxDepth, int maxItems) =>
        Failures(OutputApplier.Apply(Def, ActionOf(Def, Story, Architected), Ctx(ArchitectedStory()), StageOutput.Parse(json), ArchitectActor.Id, Op, Now, new HierarchyOptions(maxDepth, maxItems)));

    [Fact]
    public void More_entries_than_the_cap_are_refused_before_any_entry_is_read()
    {
        var violations = Limited(Chain(4), maxDepth: 8, maxItems: 3);

        var v = violations.ShouldHaveSingleItem();
        (v.Code, v.Target).ShouldBe((ViolationCode.SchemaInvalid, "items"));
        v.Message.ShouldContain("at most 3");
    }

    [Fact]
    public void Entries_at_the_cap_are_not_refused_for_length()
    {
        Limited(Chain(3), maxDepth: 8, maxItems: 3).ShouldNotContain(v => v.Message.Contains("at most"));
    }

    [Fact]
    public void A_chain_deeper_than_the_cap_is_refused_once()
    {
        var violations = Limited(Chain(4), maxDepth: 3, maxItems: 100);

        violations.Where(v => v.Message.Contains("levels")).ShouldHaveSingleItem().Message.ShouldContain("at most 3");
    }

    [Fact]
    public void A_chain_exactly_at_the_depth_cap_is_not_refused_for_depth()
    {
        Limited(Chain(3), maxDepth: 3, maxItems: 100).ShouldNotContain(v => v.Message.Contains("levels"));
    }

    [Fact]
    public void A_long_flat_list_within_the_cap_is_planned()
    {
        var json = "{\"items\": [" + string.Join(",", Enumerable.Range(0, 100).Select(i => $"{{\"key\": \"k{i}\", \"type\": \"task\", \"title\": \"T{i}\"}}")) + "]}";

        Plan(json).NewChildren.Count.ShouldBe(100);
    }
}
public class ChildDraftResolveTests
{
    private static readonly KeyMap Map = new(new Dictionary<string, WorkItemId> { ["a"] = new("S-T1"), ["b"] = new("S-T1-R1") });

    private static ChildDraft Draft(string title = "t", WorkItemId? parent = null, IEnumerable<Relation>? relations = null, string text = "x") =>
        new(TaskType, title, Backlog, parent ?? new WorkItemId("S"), new(Op, Architected), FileScope.Empty, relations ?? [],
            [new KeyValuePair<SectionName, string>(new("Description"), text)], "k");

    [Fact]
    public void Resolve_maps_parent_relations_and_markers_and_keeps_the_rest()
    {
        var resolved = Draft(
            "see {@a}",
            EntryKeys.Placeholder("b"),
            [new(RelationKind.DependsOn, EntryKeys.Placeholder("a")), new(RelationKind.DependsOn, new WorkItemId("S-T9"))],
            "{@a} and {@b} but \\{@a}").Resolve(Map);

        resolved.Title.ShouldBe("see S-T1");
        resolved.Parent.ShouldBe(new WorkItemId("S-T1-R1"));
        resolved.Relations.Select(r => r.Target).ShouldBe([new WorkItemId("S-T1"), new WorkItemId("S-T9")]);
        resolved.Sections.Single().Value.ShouldBe("S-T1 and S-T1-R1 but {@a}");
        (resolved.Key, resolved.Type, resolved.State, resolved.Origin, resolved.Scope).ShouldBe(("k", TaskType, Backlog, new Origin(Op, Architected), FileScope.Empty));
    }

    [Fact]
    public void Resolved_draft_materializes_without_placeholders()
    {
        var child = Value(Draft(parent: EntryKeys.Placeholder("a"), relations: [new(RelationKind.DependsOn, EntryKeys.Placeholder("b"))])
            .Resolve(Map).Materialize(new WorkItemId("S-T1-R2")));

        child.Parent.ShouldBe(new WorkItemId("S-T1"));
        child.Relations.Single().Target.ShouldBe(new WorkItemId("S-T1-R1"));
    }

    [Fact]
    public void Unmapped_key_is_a_programming_error()
    {
        Should.Throw<KeyNotFoundException>(() => Draft("{@zz}").Resolve(Map));
        Should.Throw<KeyNotFoundException>(() => Draft(parent: EntryKeys.Placeholder("zz")).Resolve(Map));
    }
}
