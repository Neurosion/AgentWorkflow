using System.Net;
using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Transport;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Writing;

public class ObsidianWorkItemWriterTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 9, 26, 10, 15, 30, TimeSpan.Zero);
    private static readonly ActorId Dev = new("dev-1");
    private static readonly WorkItemId Story = new("AW-US-1");
    private static readonly WorkItemId Task1 = new("AW-US-1-T1");
    private static readonly WorkItemId Task2 = new("AW-US-1-T2");

    private const string Hostile = "line\n## Injected\n---\ntitle: evil\n---\n# Top\n```\nopen fence";

    private readonly FakeVault _vault = new();

    public ObsidianWorkItemWriterTests() =>
        _vault.Legacy.TypeByIdPattern.Add(new TypeByIdPattern { Pattern = "-US-", Type = "story" });

    private async Task<Versioned<WorkItem>> Read(WorkItemId id) => (await _vault.Reader().GetAsync(id, Ct)).ShouldNotBeNull();

    private async Task<Versioned<WorkItem>> Seeded()
    {
        _vault.Add(Task2.Value, Notes.Full, "v1");
        return await Read(Task2);
    }

    private List<JsonNode> Patches() =>
        [.. _vault.Handler.Requests.Where(r => r.Method == HttpMethod.Patch).Select(r => JsonNode.Parse(r.Body)!)];

    private static string Target(JsonNode patch) =>
        patch["target"] is JsonArray path ? "#" + string.Join("/", path.Select(p => (string)p!)) : (string)patch["target"]!;

    private static void ShouldFailWith<T>(Outcome<T> outcome, ViolationCode code) =>
        outcome.ShouldBeOfType<Outcome<T>.Failed>().Violations.ShouldContain(v => v.Code == code);

    private static void ChangeEverything(WorkItem item)
    {
        item.ReplaceSection(new SectionName("Plan"), "Step two.");
        item.Retitle("Build the writer");
        item.SetScope(new FileScope(["src/Writing/**"]));
        item.AppendActivity(new ActivityKind("review-pass"), new ActivityOutcome("passed"), "ok", Dev, Now);
        item.SetRelations(RelationKind.DependsOn, [Task1, new WorkItemId("AW-US-1-T4")]);
        item.AskDecision("Which store?", ["a", "b"], Dev, Now);
        item.Claim(new Lease(Dev, Now.AddHours(1)));
        item.SetPriority(5);
        item.Assign(new RoleName("code-reviewer"));
        item.ApplyTransition(new StateName("done"), new RoleName("dev"), Dev, Now, new OperationId("op-9"), new WorkItemId("AW-US-1-T1"));
    }

    // TP-90
    [Fact]
    public async Task Patches_go_in_layout_order_with_status_last()
    {
        var read = await Seeded();
        ChangeEverything(read.Value);

        (await _vault.Writer().SaveAsync(read.Value, read.Token, Ct)).ShouldBeOfType<Outcome<ConcurrencyToken>.Ok>();

        Patches().Select(Target).ShouldBe(
            ["#AW-US-1-T2 - Build the reader/Plan", "title", "scope", "priority", "assignee", "activities", "depends-on", "decisions", "lease", "transitions", "status"]);
    }

    [Fact]
    public async Task Assignee_priority_and_record_cause_read_back()
    {
        var read = await Seeded();
        ChangeEverything(read.Value);

        await _vault.Writer().SaveAsync(read.Value, read.Token, Ct);

        var back = await Read(Task2);
        back.Store.ShouldBe(ReconcileReport.Empty);
        back.Value.Assignee.ShouldBe(new RoleName("code-reviewer"));
        back.Value.Priority.ShouldBe(5);
        back.Value.Transitions.ShouldBe(read.Value.Transitions);
        back.Value.Transitions[^1].Cause.ShouldBe(new WorkItemId("AW-US-1-T1"));
    }

    [Fact]
    public async Task Unassign_clears_the_assignee()
    {
        var read = await Seeded();
        read.Value.Assign(new RoleName("dev"));
        await _vault.Writer().SaveAsync(read.Value, read.Token, Ct);
        var assigned = await Read(Task2);

        assigned.Value.Assign(null);
        await _vault.Writer().SaveAsync(assigned.Value, assigned.Token, Ct);

        (await Read(Task2)).Value.Assignee.ShouldBeNull();
    }

    // TP-91
    [Fact]
    public async Task Stale_token_fails_on_the_first_patch_and_writes_nothing_more()
    {
        var read = await Seeded();
        ChangeEverything(read.Value);

        ShouldFailWith(await _vault.Writer().SaveAsync(read.Value, new ConcurrencyToken("v0"), Ct), ViolationCode.PreconditionFailed);

        var patch = Patches().ShouldHaveSingleItem();
        ((string?)patch["ifMatch"]).ShouldBe("v0");
        _vault.Markdown(Task2.Value).ShouldBe(Notes.Full);
    }

    // TP-92
    [Fact]
    public async Task Fault_mid_sequence_stops_and_the_reread_shows_the_torn_write()
    {
        var read = await Seeded();
        read.Value.ApplyTransition(new StateName("done"), new RoleName("dev"), Dev, Now);
        _vault.Intercept = r => r.Method == HttpMethod.Patch && r.Body.Contains("\"status\"", StringComparison.Ordinal)
            ? FakeObsidianHandler.Response(HttpStatusCode.InternalServerError)
            : null;

        await Should.ThrowAsync<StoreUnavailableException>(() => _vault.Writer().SaveAsync(read.Value, read.Token, Ct));

        _vault.Handler.Requests[^1].Method.ShouldBe(HttpMethod.Patch);
        var reread = (await Read(Task2)).Value;
        reread.State.ShouldBe(new StateName("in-review"));
        reread.Transitions[^1].To.ShouldBe(new StateName("done"));
    }

    // TP-93
    [Fact]
    public async Task Each_later_patch_carries_the_token_the_previous_one_produced()
    {
        var read = await Seeded();
        ChangeEverything(read.Value);
        var versions = new List<string>();
        _vault.Intercept = r =>
        {
            if (r.Method == HttpMethod.Patch)
            {
                versions.Add(_vault.Version(Task2.Value)!);
            }

            return null;
        };

        var saved = await _vault.Writer().SaveAsync(read.Value, read.Token, Ct);

        Patches().Select(p => (string)p["ifMatch"]!).ShouldBe(versions);
        versions[0].ShouldBe("v1");
        versions.Distinct().Count().ShouldBe(versions.Count);
        saved.ShouldBe(Outcome.Ok(new ConcurrencyToken(_vault.Version(Task2.Value)!)));
    }

    // TP-94
    [Fact]
    public async Task List_fields_are_replaced_whole()
    {
        var read = await Seeded();
        ChangeEverything(read.Value);
        read.Value.ResolveActivity(0, Now);

        await _vault.Writer().SaveAsync(read.Value, read.Token, Ct);

        var patches = Patches();
        patches.ShouldAllBe(p => (string)p["operation"]! == "replace");
        patches.Count(p => Target(p) == "activities").ShouldBe(1);
        patches.Single(p => Target(p) == "activities")["value"]!.AsArray().Count.ShouldBe(2);
        patches.Single(p => Target(p) == "transitions")["value"]!.AsArray().Count.ShouldBe(3);
        patches.Single(p => Target(p) == "decisions")["value"]!.AsArray().Count.ShouldBe(2);
        patches.Single(p => Target(p) == "scope")["value"]!.AsArray().Select(v => (string)v!).ShouldBe(["src/Writing/**"]);
    }

    [Fact]
    public async Task An_activity_ref_is_written_to_the_note()
    {
        var read = await Seeded();
        read.Value.AppendActivity(new ActivityKind("decision.answered"), new ActivityOutcome("answered"), null, Dev, Now, @ref: new ActivityRef("AW-US-1-D1"));

        await _vault.Writer().SaveAsync(read.Value, read.Token, Ct);

        Patches().Single(p => Target(p) == "activities")["value"]!.AsArray().Last()!["ref"]!.GetValue<string>().ShouldBe("AW-US-1-D1");
    }

    // TP-95
    [Theory]
    [InlineData("depends-on")]
    [InlineData("blocks")]
    [InlineData("relates-to")]
    public async Task Relation_kind_round_trips_as_links(string kindName)
    {
        _vault.Reading.RelationKinds.Add("relates-to");
        var kind = new RelationKind(kindName);
        var read = await Seeded();
        read.Value.SetRelations(kind, [Story, Task1]);

        await _vault.Writer().SaveAsync(read.Value, read.Token, Ct);

        Patches().Single()["value"]!.AsArray().Select(v => (string)v!).ShouldBe(["[[AW-US-1]]", "[[AW-US-1-T1]]"]);
        (await Read(Task2)).Value.Relations.Where(r => r.Kind == kind).ShouldBe([new Relation(kind, Story), new Relation(kind, Task1)]);
    }

    // TP-96
    [Fact]
    public async Task No_pending_changes_means_no_request()
    {
        var read = await Seeded();
        _vault.Handler.Requests.Count.ShouldBeGreaterThan(0);
        var before = _vault.Handler.Requests.Count;

        (await _vault.Writer().SaveAsync(read.Value, read.Token, Ct)).ShouldBe(Outcome.Ok(read.Token));

        _vault.Handler.Requests.Count.ShouldBe(before);
    }

    // TP-97
    [Fact]
    public async Task Hostile_text_cannot_add_headings_or_break_frontmatter()
    {
        var read = await Seeded();
        read.Value.ReplaceSection(new SectionName("Plan"), Hostile);
        read.Value.ReplaceSection(new SectionName("Notes"), Hostile);
        read.Value.AppendActivity(new ActivityKind("review-pass"), new ActivityOutcome("passed"), Hostile, Dev, Now);
        read.Value.AskDecision(Hostile, [Hostile], Dev, Now);

        (await _vault.Writer().SaveAsync(read.Value, read.Token, Ct)).ShouldBeOfType<Outcome<ConcurrencyToken>.Ok>();

        var note = MarkdownNote.Parse(_vault.Markdown(Task2.Value)!);
        note.Problems.ShouldBeEmpty();
        note.Sections.Select(s => s.Name).ShouldBe(["Description", "Detail", "Plan", "Notes"]);
        var reread = await Read(Task2);
        reread.Store.Blocking.ShouldBeEmpty();
        reread.Value.Title.ShouldBe("Build the reader");
        reread.Value.Activities[^1].Note.ShouldBe(Hostile);
        reread.Value.Decisions[^1].Question.ShouldBe(Hostile);
        reread.Value.Decisions[^1].Options.ShouldBe([Hostile]);
    }

    [Fact]
    public async Task Nested_heading_named_like_a_section_is_not_the_patch_target()
    {
        var read = await Seeded();
        read.Value.ReplaceSection(new SectionName("Description"), "Intro.\n\n### Plan\n\nnested text");
        (await _vault.Writer().SaveAsync(read.Value, read.Token, Ct)).ShouldBeOfType<Outcome<ConcurrencyToken>.Ok>();

        var again = await Read(Task2);
        again.Value.ReplaceSection(new SectionName("Plan"), "Top plan.");
        (await _vault.Writer().SaveAsync(again.Value, again.Token, Ct)).ShouldBeOfType<Outcome<ConcurrencyToken>.Ok>();

        var note = MarkdownNote.Parse(_vault.Markdown(Task2.Value)!);
        note.Sections.Single(s => s.Level == 2 && s.Name == "Plan").Content.Trim().ShouldBe("Top plan.");
        note.Sections.Single(s => s.Level == 3 && s.Name == "Plan").Content.Trim().ShouldBe("nested text");
    }

    // A hand-made note without an H1: new sections must land at level 2 or the reader never sees them.
    [Fact]
    public async Task New_sections_on_a_note_without_a_title_heading_read_back()
    {
        _vault.Add(Story.Value, Notes.Typed("story", "backlog", body: "Loose intro."));
        var read = await Read(Story);
        read.Value.ReplaceSection(new SectionName("Description"), "D.");
        read.Value.ReplaceSection(new SectionName("Use Cases"), "U.");

        (await _vault.Writer().SaveAsync(read.Value, read.Token, Ct)).ShouldBeOfType<Outcome<ConcurrencyToken>.Ok>();

        var sections = (await Read(Story)).Value.Sections;
        (sections[new SectionName("Description")], sections[new SectionName("Use Cases")]).ShouldBe(("D.", "U."));
        MarkdownNote.Parse(_vault.Markdown(Story.Value)!).TitleHeading.ShouldBe(Story.Value);
    }

    [Fact]
    public async Task Section_name_with_a_line_break_is_rejected_before_any_write()
    {
        var read = await Seeded();
        read.Value.ReplaceSection(new SectionName("Plan\n## Evil"), "x");

        ShouldFailWith(await _vault.Writer().SaveAsync(read.Value, read.Token, Ct), ViolationCode.Rejected);

        _vault.Writes.ShouldBeEmpty();
    }

    private static WorkItem NewTask(string content = "Do it.") =>
        WorkItem.Create(
                Task1,
                new ItemTypeName("task"),
                "First task",
                new StateName("backlog"),
                Story,
                new Origin(new OperationId("op-1"), new StateName("architecting")),
                new FileScope(["src/**"]),
                [new Relation(RelationKind.DependsOn, Task2), new Relation(RelationKind.Blocks, new WorkItemId("AW-US-1-T3"))],
                [KeyValuePair.Create(new SectionName("Description"), content), KeyValuePair.Create(new SectionName("Plan"), "Plan it.")])
            .ShouldBeOfType<Outcome<WorkItem>.Ok>().Value;

    // TP-98
    [Fact]
    public async Task Created_item_is_published_whole_and_reads_back_equal()
    {
        var item = NewTask();

        var saved = await _vault.Writer().SaveAsync(item, null, Ct);

        saved.ShouldBe(Outcome.Ok(new ConcurrencyToken(_vault.Version(Task1.Value)!)));
        _vault.Handler.Requests.ShouldContain(r => r.Method.Method == "MOVE");
        Patches().ShouldBeEmpty();
        var read = await Read(Task1);
        read.Store.ShouldBe(ReconcileReport.Empty);
        var back = read.Value;
        back.Type.ShouldBe(item.Type);
        back.Title.ShouldBe(item.Title);
        back.State.ShouldBe(item.State);
        back.Parent.ShouldBe(item.Parent);
        back.Origin.ShouldBe(item.Origin);
        back.Scope.ShouldBe(item.Scope);
        back.Lease.ShouldBeNull();
        back.Relations.ShouldBe(item.Relations, ignoreOrder: true);
        back.Sections.ShouldBe(item.Sections, ignoreOrder: true);
        back.Activities.ShouldBeEmpty();
        back.Transitions.ShouldBeEmpty();
        back.Decisions.ShouldBeEmpty();
    }

    [Fact]
    public async Task Created_item_with_later_changes_reads_back_with_them()
    {
        var item = NewTask(Hostile);
        item.Claim(new Lease(Dev, Now));
        item.Assign(new RoleName("dev"));
        item.ApplyTransition(new StateName("in-progress"), new RoleName("dev"), Dev, Now, cause: Story);

        await _vault.Writer().SaveAsync(item, null, Ct);

        var read = await Read(Task1);
        read.Store.ShouldBe(ReconcileReport.Empty);
        read.Value.Lease.ShouldBe(new Lease(Dev, Now));
        read.Value.State.ShouldBe(new StateName("in-progress"));
        read.Value.Transitions.ShouldBe(item.Transitions);
        read.Value.Assignee.ShouldBe(new RoleName("dev"));
        read.Value.Sections.Keys.ShouldBe([new SectionName("Description"), new SectionName("Plan")], ignoreOrder: true);
    }

    [Fact]
    public async Task Create_over_an_existing_id_is_already_exists_and_leaves_it_untouched()
    {
        _vault.Add(Task1.Value, Notes.Typed("task", "done"), "v1");

        ShouldFailWith(await _vault.Writer().SaveAsync(NewTask(), null, Ct), ViolationCode.AlreadyExists);

        _vault.Markdown(Task1.Value).ShouldBe(Notes.Typed("task", "done"));
    }

    [Fact]
    public async Task Token_must_match_the_kind_of_save()
    {
        var read = await Seeded();
        read.Value.Retitle("x");

        ShouldFailWith(await _vault.Writer().SaveAsync(read.Value, null, Ct), ViolationCode.Rejected);
        ShouldFailWith(await _vault.Writer().SaveAsync(NewTask(), read.Token, Ct), ViolationCode.Rejected);
        _vault.Writes.ShouldBeEmpty();
    }

    // TP-99
    [Fact]
    public async Task Legacy_note_and_its_embedded_child_are_rejected_without_writes()
    {
        _vault.Add(Story.Value, """
            ---
            title: Legacy story
            status: architected
            ---
            # AW-US-1

            ## Tasks

            - **AW-US-1-T1**: First. status: backlog
            """);
        var story = await Read(Story);
        var child = await Read(Task1);
        story.Value.Retitle("New");
        child.Value.Claim(new Lease(Dev, Now));

        ShouldFailWith(await _vault.Writer().SaveAsync(story.Value, story.Token, Ct), ViolationCode.LegacyFormat);
        ShouldFailWith(await _vault.Writer().SaveAsync(child.Value, child.Token, Ct), ViolationCode.LegacyFormat);

        _vault.Writes.ShouldBeEmpty();
    }

    // TP-287
    [Fact]
    public async Task Derived_relations_are_never_written_and_hierarchy_only_at_create()
    {
        await _vault.Writer().SaveAsync(NewTask(), null, Ct);
        var created = MarkdownNote.Parse(_vault.Markdown(Task1.Value)!);
        created.Get(NoteKeys.Parent).ShouldNotBeNull();
        created.Get(NoteKeys.Type).ShouldNotBeNull();
        created.Get("references").ShouldBeNull();
        created.Get("child").ShouldBeNull();

        var read = await Seeded();
        read.Value.Relations.ShouldContain(r => r.Kind == RelationKind.References);
        ChangeEverything(read.Value);
        await _vault.Writer().SaveAsync(read.Value, read.Token, Ct);

        Patches().Select(Target).ShouldNotContain(t => t == "parent" || t == "type" || t == "references" || t == "child");
    }
}
