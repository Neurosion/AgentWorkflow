using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using Shouldly;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;

public class WorkItemNoteMapperTests
{
    private static readonly WorkItemId Id = new("AW-US-1-T2");
    private static readonly IReadOnlySet<RelationKind> Readable = NoteKeys.ReadableRelations(["supersedes"]);
    private static readonly DateTimeOffset Nine = new(2026, 9, 26, 9, 0, 0, TimeSpan.Zero);

    private static (WorkItem Item, ReconcileReport Store) Map(string markdown, params WorkItemId[] children)
    {
        var findings = new StoreFindings();
        var note = MarkdownNote.Parse(markdown);
        var type = note.Get(NoteKeys.Type) is YamlScalarNode { Value: { Length: > 0 } t } ? new ItemTypeName(t) : new ItemTypeName("story");
        var item = WorkItemNoteMapper.Map(Id, type, note, children, Readable, findings);
        return (item, findings.ToReport());
    }

    private static Violation SingleBlocking(ReconcileReport store, ViolationCode code)
    {
        var violation = store.Blocking.ShouldHaveSingleItem();
        violation.Code.ShouldBe(code);
        return violation;
    }

    [Fact]
    public void Scalar_frontmatter_keys_become_typed_custom_fields()
    {
        var (item, _) = Map("---\ntype: task\nstatus: backlog\nestimate: 3\nurgent: true\nteam: platform\nquoted: \"7\"\nlist: [a, b]\nBad Key: x\n---\n");

        item.Fields.ToDictionary(f => f.Key, f => (f.Value.Type, f.Value.Text)).ShouldBe(new Dictionary<string, (AgentWorkflow.Domain.Workflows.FieldType, string)>
        {
            ["estimate"] = (AgentWorkflow.Domain.Workflows.FieldType.Number, "3"),
            ["urgent"] = (AgentWorkflow.Domain.Workflows.FieldType.Flag, "true"),
            ["team"] = (AgentWorkflow.Domain.Workflows.FieldType.Text, "platform"),
            ["quoted"] = (AgentWorkflow.Domain.Workflows.FieldType.Text, "7"),
        }, ignoreOrder: true);
    }

    [Fact]
    public void Typed_note_maps_every_field()
    {
        var (item, store) = Map(Notes.Full);

        store.ShouldBe(ReconcileReport.Empty);
        item.ShouldSatisfyAllConditions(
            i => i.Type.ShouldBe(new ItemTypeName("task")),
            i => i.Parent.ShouldBe(new WorkItemId("AW-US-1")),
            i => i.State.ShouldBe(new StateName("in-review")),
            i => i.Title.ShouldBe("Build the reader"),
            i => i.Lease.ShouldBe(new Lease(new ActorId("dev-1"), new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero))),
            i => i.MalformedLease.ShouldBeNull(),
            i => i.Priority.ShouldBe(2),
            i => i.Scope.Globs.ShouldBe(["src/Reading/**", "tests/Reading/**"]),
            i => i.Origin.ShouldBe(new Origin(new OperationId("op-1"), new StateName("architecting"))),
            i => i.Tags.ShouldBe(["mcp"]),
            i => i.Relations.ShouldBe(
            [
                new Relation(RelationKind.DependsOn, new WorkItemId("AW-US-1-T1")),
                new Relation(RelationKind.Blocks, new WorkItemId("AW-US-1-T3")),
                new Relation(RelationKind.References, new WorkItemId("AW-US-9")),
            ]),
            i => i.Activities.ShouldHaveSingleItem().ShouldBe(new Activity(
                ActivityKind.ReviewPass, ActivityOutcome.Findings, "two issues", new ActorId("reviewer-1"), Nine.AddHours(1), Nine.AddHours(2),
                [new FindingRecord("Naming", "Rename it.")], new ActivityRef("AW-US-9-D1"))),
            i => i.Transitions.ShouldBe(
            [
                new TransitionRecord(new StateName("backlog"), new StateName("in-progress"), new RoleName("dev"), new ActorId("dev-1"), Nine),
                new TransitionRecord(new StateName("in-progress"), new StateName("in-review"), new RoleName("dev"), new ActorId("dev-1"), Nine.AddMinutes(30), new OperationId("op-2")),
            ]),
            i => i.Sections.Keys.Select(k => k.Value).ShouldBe(["Description", "Detail", "Plan"], ignoreOrder: true),
            i => i.Sections[new SectionName("Description")].ShouldBe("Read notes. See [[AW-US-9]].\n\n### Detail\n\nNested."),
            i => i.PendingChanges.ShouldBeEmpty());
    }

    [Fact]
    public void Child_relation_comes_from_the_index_never_from_the_note()
    {
        var (item, _) = Map(Notes.Typed("story", "backlog", "child:\n  - \"[[AW-X-9]]\""), new WorkItemId("AW-US-1-T2-F1"));

        item.Relations.Where(r => r.Kind == RelationKind.Child).ShouldBe([new Relation(RelationKind.Child, new WorkItemId("AW-US-1-T2-F1"))]);
    }

    [Theory]
    [InlineData("\"[[AW-US-1]]\"")]
    [InlineData("\"[[AW-US-1|Story]]\"")]
    [InlineData("\"[[AW-US-1#Plan]]\"")]
    [InlineData("\"[[ AW-US-1 ]]\"")]
    public void Link_variants_name_the_same_id(string link)
    {
        var (item, store) = Map(Notes.Typed("task", "backlog", $"parent: {link}\ndepends-on:\n  - {link}"));

        store.ShouldBe(ReconcileReport.Empty);
        item.Parent.ShouldBe(new WorkItemId("AW-US-1"));
        item.Relations.ShouldBe([new Relation(RelationKind.DependsOn, new WorkItemId("AW-US-1"))]);
    }

    [Theory]
    [InlineData("AW-US-1")]
    [InlineData("\"[[../x]]\"")]
    [InlineData("\"[[a/b]]\"")]
    public void Bare_or_unsafe_id_in_a_relation_list_is_blocking_not_silent(string value)
    {
        var (item, store) = Map(Notes.Typed("task", "backlog", $"depends-on:\n  - {value}"));

        item.Relations.ShouldBeEmpty();
        SingleBlocking(store, ViolationCode.MalformedNote).Message.ShouldContain("depends-on");
    }

    [Theory]
    [InlineData("AW-US-1")]
    [InlineData("\n  - \"[[AW-US-1]]\"")]
    [InlineData("\n  - \"[[AW-US-1]]\"\n  - AW-US-2")]
    [InlineData("\n  id: \"[[AW-US-1]]\"")]
    [InlineData("42")]
    [InlineData("[[AW-US-1]]")]
    public void Parent_that_names_no_link_is_illegal_child_and_never_guessed(string value)
    {
        var (item, store) = Map(Notes.Typed("task", "backlog", $"parent: {value}"));

        item.Parent.ShouldBeNull();
        item.Relations.ShouldNotContain(r => r.Kind == RelationKind.Parent);
        SingleBlocking(store, ViolationCode.IllegalChild).Target.ShouldBe(Id.Value);
    }

    // Reconcile counts parent values (Parent + parent relations) and reports illegal-child with all of them.
    [Theory]
    [InlineData("\n  - \"[[AW-US-1]]\"\n  - \"[[AW-US-2]]\"", "AW-US-2")]
    [InlineData("\n  - \"[[AW-US-1]]\"\n  - \"[[AW-US-1]]\"", "AW-US-1")]
    public void Several_parent_links_surface_every_value_for_reconcile(string value, string extra)
    {
        var (item, store) = Map(Notes.Typed("task", "backlog", $"parent: {value}"));

        item.Parent.ShouldBe(new WorkItemId("AW-US-1"));
        item.Relations.ShouldBe([new Relation(RelationKind.Parent, new WorkItemId(extra))]);
        store.ShouldBe(ReconcileReport.Empty);
    }

    // Link-valued keys the definition doesn't declare (up, related, ...) belong to other vault tooling.
    [Fact]
    public void Only_stored_and_declared_relation_kinds_are_read()
    {
        var (item, store) = Map(Notes.Typed("story", "backlog", "supersedes: \"[[WI-075]]\"\nup: \"[[WI-1]]\"\nrelated: [\"[[WI-2]]\"]\nrepo: AgentWorkflow"));

        item.Relations.ShouldBe([new Relation(new RelationKind("supersedes"), new WorkItemId("WI-075"))]);
        store.ShouldBe(ReconcileReport.Empty);
    }

    [Fact]
    public void Declared_relation_that_names_no_link_is_blocking() =>
        SingleBlocking(Map(Notes.Typed("story", "backlog", "supersedes: WI-075")).Store, ViolationCode.MalformedNote).Message.ShouldContain("supersedes");

    [Theory]
    [InlineData("child")]
    [InlineData("parent")]
    [InlineData("references")]
    [InlineData("status")]
    [InlineData(" ")]
    public void Hierarchy_references_reserved_and_invalid_kinds_are_never_readable(string kind) =>
        NoteKeys.ReadableRelations([kind]).ShouldBe(NoteKeys.StoredRelations, ignoreOrder: true);

    [Fact]
    public void Prose_references_are_deduped_and_skip_self_typed_ids_and_code()
    {
        const string body = """
            ## Notes

            See [[AW-9]], [[AW-9|again]], [[AW-US-1-T2]] (self), [[AW-US-1-T1]] (typed), [[AW-US-1]] (parent), [[AW-C-1]] (child).
            Inline `[[AW-CODE-1]]` is code.

            ```
            [[AW-FENCED-1]]
            ```
            """;

        var (item, _) = Map(
            Notes.Typed("task", "backlog", "parent: \"[[AW-US-1]]\"\ndepends-on: [\"[[AW-US-1-T1]]\"]", body),
            new WorkItemId("AW-C-1"));

        item.Relations.Where(r => r.Kind == RelationKind.References).ShouldBe([new Relation(RelationKind.References, new WorkItemId("AW-9"))]);
    }

    [Theory]
    [InlineData("lease:\n  owner: dev-1")]
    [InlineData("lease:\n  expires: 2026-09-26T12:00:00Z")]
    [InlineData("lease:\n  owner: dev-1\n  expires: not-a-time")]
    [InlineData("lease: dev-1")]
    [InlineData("lease: [dev-1]")]
    public void Malformed_lease_reads_as_no_lease_with_raw_value(string lease)
    {
        var (item, store) = Map(Notes.Typed("task", "backlog", lease));

        item.Lease.ShouldBeNull();
        item.MalformedLease.ShouldNotBeNullOrWhiteSpace();
        store.IsBlocking.ShouldBeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("lease: null")]
    [InlineData("lease:")]
    public void Absent_lease_is_no_lease_and_not_malformed(string lease)
    {
        var (item, _) = Map(Notes.Typed("task", "backlog", lease));

        item.Lease.ShouldBeNull();
        item.MalformedLease.ShouldBeNull();
    }

    [Fact]
    public void Assignee_is_read_as_a_role() =>
        Map(Notes.Typed("task", "backlog", "assignee: code-reviewer")).Item.Assignee.ShouldBe(new RoleName("code-reviewer"));

    [Theory]
    [InlineData("")]
    [InlineData("assignee:")]
    [InlineData("assignee: \"  \"")]
    [InlineData("assignee: [dev]")]
    public void Missing_or_non_text_assignee_is_unassigned_without_violation(string assignee)
    {
        var (item, store) = Map(Notes.Typed("task", "backlog", assignee));

        item.Assignee.ShouldBeNull();
        store.ShouldBe(ReconcileReport.Empty);
    }

    [Fact]
    public void Transition_cause_is_read()
    {
        var (item, store) = Map(Notes.Typed("task", "done", "transitions:\n  - {from: backlog, to: done, role: effect, actor: effect, at: 2026-09-26T09:00:00Z, op: op-1, cause: \"AW-US-1-T1\"}"));

        store.ShouldBe(ReconcileReport.Empty);
        item.Transitions.ShouldHaveSingleItem().ShouldBe(new TransitionRecord(
            new StateName("backlog"), new StateName("done"), new RoleName("effect"), new ActorId("effect"), Nine, new OperationId("op-1"), new WorkItemId("AW-US-1-T1")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("priority: high")]
    [InlineData("priority: 1.5")]
    [InlineData("priority: [1]")]
    public void Missing_or_non_integer_priority_is_null_without_violation(string priority)
    {
        var (item, store) = Map(Notes.Typed("task", "backlog", priority));

        item.Priority.ShouldBeNull();
        store.ShouldBe(ReconcileReport.Empty);
    }

    [Fact]
    public void Unknown_type_is_read_verbatim()
    {
        var (item, store) = Map(Notes.Typed("epic-of-doom", "whatever"));

        item.Type.ShouldBe(new ItemTypeName("epic-of-doom"));
        item.State.ShouldBe(new StateName("whatever"));
        store.ShouldBe(ReconcileReport.Empty);
    }

    [Theory]
    [InlineData("next-child:\n  T: 18\n  F: 46")]
    [InlineData("migration:\n  op: op-9\n  expires: 2026-09-26T12:00:00Z")]
    [InlineData("aw-create-nonce: 0123456789abcdef0123456789abcdef")]
    [InlineData("next-child: {T: 3}\nmigration: {op: m, expires: x}\naw-create-nonce: n")]
    public void Allocation_migration_and_nonce_keys_leave_the_item_unchanged(string keys)
    {
        var plain = Map(Notes.Full);
        var withKeys = Map(Notes.Full.Replace("tags:\n  - mcp\n", $"tags:\n  - mcp\n{keys}\n", StringComparison.Ordinal));

        withKeys.Store.ShouldBe(ReconcileReport.Empty);
        Snapshot(withKeys.Item).ShouldBe(Snapshot(plain.Item));
    }

    [Theory]
    [InlineData("activities:\n  - kind: build\n    outcome: clean\n    actor: a", "activities[0]")]
    [InlineData("activities:\n  - kind: build\n    outcome: clean\n    actor: a\n    at: 2026-09-26T10:00:00Z\n    findings:\n      - title: t", "activities[0]")]
    [InlineData("transitions:\n  - from: a\n    to: b", "transitions[0]")]
    [InlineData("transitions: backlog", "transitions")]
    [InlineData("origin:\n  op: o", "origin")]
    [InlineData("scope: [\"/abs/**\"]", "scope")]
    [InlineData("scope: src/**", "scope")]
    [InlineData("title: [a]", "title")]
    [InlineData("tags:\n  a: b", "tags")]
    public void Malformed_value_is_blocking_malformed_note_naming_the_key(string yaml, string key)
    {
        var markdown = yaml.StartsWith("title:", StringComparison.Ordinal)
            ? Notes.With($"type: task\nstatus: backlog\n{yaml}")
            : Notes.Typed("task", "backlog", yaml);

        var (_, store) = Map(markdown);

        SingleBlocking(store, ViolationCode.MalformedNote).Message.ShouldContain(key);
    }

    [Theory]
    [InlineData("no frontmatter at all")]
    [InlineData("---\ntype: task\nstatus: backlog\n")]
    [InlineData("---\ntype: task\ntype: story\n---\n")]
    [InlineData("---\n- a\n- b\n---\n")]
    [InlineData("---\ntitle: [unclosed\n---\n")]
    [InlineData("---\ntype: task\n---\n")]
    public void Unreadable_frontmatter_is_blocking_never_an_exception(string markdown)
    {
        var (item, store) = Map(markdown);

        item.Id.ShouldBe(Id);
        store.Blocking.ShouldContain(v => v.Code == ViolationCode.MalformedNote);
    }

    [Fact]
    public void Alias_bomb_in_a_malformed_value_is_not_expanded()
    {
        var levels = string.Join('\n', Enumerable.Range(1, 30).Select(i => $"l{i}: &l{i} [*l{i - 1}, *l{i - 1}, *l{i - 1}]"));
        var markdown = Notes.Typed("task", "backlog", $"l0: &l0 x\n{levels}\nlease: *l30");

        var (item, _) = Map(markdown);

        item.MalformedLease!.Length.ShouldBeLessThanOrEqualTo(501);
    }

    [Fact]
    public void Duplicate_and_setext_headings_first_wins_and_setext_is_text()
    {
        var (item, _) = Map(Notes.Typed("task", "backlog", body: "## A\none\n## A\ntwo\nSetext\n------\n"));

        item.Sections.ShouldHaveSingleItem().Value.ShouldBe("one");
    }

    private static object Snapshot(WorkItem i) => new
    {
        i.Id, i.Type, i.Parent, i.Title, i.State, i.Lease, i.MalformedLease, i.Priority, i.Scope, i.Origin,
        Tags = string.Join(',', i.Tags),
        Relations = string.Join(',', i.Relations),
        Sections = string.Join(',', i.Sections.OrderBy(s => s.Key.Value).Select(s => $"{s.Key}={s.Value}")),
        Activities = string.Join(',', i.Activities),
        Transitions = string.Join(',', i.Transitions),
    };
}
