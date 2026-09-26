using System.Net;
using System.Security.Authentication;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Transport;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;

public class ObsidianWorkItemReaderTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private const string LegacyStory = """
        ---
        title: Legacy story
        status: architected
        ---
        # AW-US-1

        ## Tasks

        - **AW-US-1-T1**: First. status: done
        - **AW-US-1-T2**: Second. status: backlog
          - depends-on: [[AW-US-1-T1]]

        ## Flags

        - **F-1** (open, dev, design-gap): A flag.
        """;

    private readonly FakeVault _vault = new();

    public ObsidianWorkItemReaderTests() =>
        _vault.Legacy.TypeByIdPattern.Add(new TypeByIdPattern { Pattern = "-US-", Type = "story" });

    private static WorkItemId Id(string value) => new(value);

    private static string Task(string parent, string status = "backlog", string extra = "") =>
        Notes.Typed("task", status, $"parent: \"[[{parent}]]\"\n{extra}");

    [Fact]
    public async Task Get_reads_version_before_note_and_derives_children_from_their_parent()
    {
        _vault.Add("AW-US-2", Notes.Typed("story", "backlog"), "v7").Add("AW-US-2-T1", Task("AW-US-2")).Add("AW-US-3-T1", Task("AW-US-3"));

        var read = (await _vault.Reader().GetAsync(Id("AW-US-2"), Ct)).ShouldNotBeNull();

        read.Token.ShouldBe(new ConcurrencyToken("v7"));
        read.Store.ShouldBe(ReconcileReport.Empty);
        read.Value.Relations.ShouldBe([new Relation(RelationKind.Child, Id("AW-US-2-T1"))]);
        var gets = _vault.Handler.Requests.Where(r => r.Method == HttpMethod.Get).ToList();
        gets[0].Headers["Accept"].ShouldContain("document-map");
        gets[1].Headers["Accept"].ShouldBe("text/markdown");
        _vault.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task Missing_note_reads_as_null()
    {
        (await _vault.Reader().GetAsync(Id("AW-US-9"), Ct)).ShouldBeNull();
        (await _vault.Reader().GetAsync(Id("AW-US-9-T1"), Ct)).ShouldBeNull();
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("a/b")]
    public async Task Unsafe_id_reads_as_null_without_a_request(string id)
    {
        (await _vault.Reader().GetAsync(Id(id), Ct)).ShouldBeNull();

        _vault.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Legacy_note_gets_type_by_id_pattern_embedded_children_and_legacy_format_warning()
    {
        _vault.Add("AW-US-1", LegacyStory, "v3");

        var read = (await _vault.Reader().GetAsync(Id("AW-US-1"), Ct)).ShouldNotBeNull();

        read.Value.Type.ShouldBe(new ItemTypeName("story"));
        read.Value.State.ShouldBe(new StateName("architected"));
        read.Value.Relations.Where(r => r.Kind == RelationKind.Child).Select(r => r.Target.Value)
            .ShouldBe(["AW-US-1-T1", "AW-US-1-T2", "AW-US-1-F1"], ignoreOrder: true);
        read.Store.IsBlocking.ShouldBeFalse();
        read.Store.Warnings.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.LegacyFormat);
    }

    [Fact]
    public async Task Legacy_note_without_matching_pattern_is_undeclared_type_blocking()
    {
        _vault.Add("WI-075", LegacyStory.Replace("AW-US-1", "WI-075", StringComparison.Ordinal));

        var read = (await _vault.Reader().GetAsync(Id("WI-075"), Ct)).ShouldNotBeNull();

        read.Store.Blocking.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.UndeclaredType);
        read.Store.Warnings.ShouldContain(v => v.Code == ViolationCode.LegacyFormat);
    }

    [Fact]
    public async Task Embedded_child_is_read_by_its_own_id_with_the_parent_token()
    {
        _vault.Add("AW-US-1", LegacyStory, "v3");

        var read = (await _vault.Reader().GetAsync(Id("AW-US-1-T2"), Ct)).ShouldNotBeNull();

        read.Token.ShouldBe(new ConcurrencyToken("v3"));
        read.Value.ShouldSatisfyAllConditions(
            t => t.Type.ShouldBe(new ItemTypeName("task")),
            t => t.Parent.ShouldBe(Id("AW-US-1")),
            t => t.State.ShouldBe(new StateName("backlog")),
            t => t.Relations.ShouldBe([new Relation(RelationKind.DependsOn, Id("AW-US-1-T1"))]));
        read.Store.Warnings.ShouldContain(v => v.Code == ViolationCode.LegacyFormat);
        _vault.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task Legacy_children_are_embedded_union_notes_and_embedded_wins_a_duplicate()
    {
        _vault.Add("AW-US-1", LegacyStory, "v3")
            .Add("AW-US-1-T2", Task("AW-US-1", "in-progress"), "c1")
            .Add("AW-US-1-T7", Task("AW-US-1"), "c2");
        var reader = _vault.Reader();

        var parent = (await reader.GetAsync(Id("AW-US-1"), Ct)).ShouldNotBeNull();
        var duplicate = (await reader.GetAsync(Id("AW-US-1-T2"), Ct)).ShouldNotBeNull();

        parent.Value.Relations.Where(r => r.Kind == RelationKind.Child).Select(r => r.Target.Value)
            .ShouldBe(["AW-US-1-T1", "AW-US-1-T2", "AW-US-1-F1", "AW-US-1-T7"], ignoreOrder: true);
        parent.Store.Warnings.ShouldContain(new Violation(ViolationCode.MigrationIncomplete, "Child is both embedded and a note; the embedded entry is read.", "AW-US-1-T2"));
        duplicate.Value.State.ShouldBe(new StateName("backlog"));
        duplicate.Token.ShouldBe(new ConcurrencyToken("v3"));
        duplicate.Store.Warnings.ShouldContain(v => v.Code == ViolationCode.MigrationIncomplete);
    }

    [Fact]
    public async Task Link_bullets_resolve_to_child_notes_and_bad_links_are_unparseable()
    {
        const string halfMigrated = """
            ---
            title: Half migrated
            status: architected
            ---
            ## Tasks

            - [[AW-US-1-T1]]
            - [[AW-US-1-T2]]
            - [[AW-US-1-T3]]
            - **AW-US-1-T4**: Still embedded. status: backlog

            ## Flags

            - **F-1** (open, dev, gap): Still embedded.
            """;
        _vault.Add("AW-US-1", halfMigrated)
            .Add("AW-US-1-T1", Task("AW-US-1", "done"))
            .Add("AW-US-1-T2", Task("AW-US-9"));

        var read = (await _vault.Reader().GetAsync(Id("AW-US-1"), Ct)).ShouldNotBeNull();

        read.Value.Relations.Where(r => r.Kind == RelationKind.Child).Select(r => r.Target.Value)
            .ShouldBe(["AW-US-1-T1", "AW-US-1-T4", "AW-US-1-F1"], ignoreOrder: true);
        read.Store.Blocking.Select(v => (v.Code, v.Message)).ShouldBe(
        [
            (ViolationCode.LegacyUnparseable, "Link [[AW-US-1-T2]] names no note whose parent is this item."),
            (ViolationCode.LegacyUnparseable, "Link [[AW-US-1-T3]] names no note whose parent is this item."),
        ]);
        var child = (await _vault.Reader().GetAsync(Id("AW-US-1-T1"), Ct)).ShouldNotBeNull();
        child.Value.State.ShouldBe(new StateName("done"));
        child.Store.ShouldBe(ReconcileReport.Empty);
    }

    [Fact]
    public async Task Unparseable_bullet_blocks_the_parent_but_the_read_succeeds()
    {
        _vault.Add("AW-US-1", LegacyStory.Replace("- **F-1** (open, dev, design-gap): A flag.", "- F-1 broken", StringComparison.Ordinal));

        var read = (await _vault.Reader().GetAsync(Id("AW-US-1"), Ct)).ShouldNotBeNull();

        read.Store.Blocking.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.LegacyUnparseable);
        read.Value.Relations.Count(r => r.Kind == RelationKind.Child).ShouldBe(2);
    }

    [Fact]
    public async Task Legacy_status_undeclared_for_the_child_type_is_read_verbatim()
    {
        _vault.Add("AW-US-1", LegacyStory.Replace("status: done", "status: shipped-ish", StringComparison.Ordinal));

        var read = (await _vault.Reader().GetAsync(Id("AW-US-1-T1"), Ct)).ShouldNotBeNull();

        read.Value.State.ShouldBe(new StateName("shipped-ish"));
    }

    [Fact]
    public async Task Sections_returns_only_requested_headings_with_subheadings()
    {
        _vault.Add("AW-US-1-T2", Notes.Full, "v5");

        var read = (await _vault.Reader().GetSectionsAsync(Id("AW-US-1-T2"), [new("Description"), new("Missing")], Ct)).ShouldNotBeNull();

        read.Token.ShouldBe(new ConcurrencyToken("v5"));
        read.Value.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            s => s.Key.ShouldBe(new SectionName("Description")),
            s => s.Value.ShouldContain("### Detail"));
    }

    [Fact]
    public async Task Sections_of_an_embedded_child_come_from_its_bullet()
    {
        _vault.Add("AW-US-1", LegacyStory, "v3");

        var read = (await _vault.Reader().GetSectionsAsync(Id("AW-US-1-F1"), [new("Description")], Ct)).ShouldNotBeNull();

        read.Token.ShouldBe(new ConcurrencyToken("v3"));
        read.Value[new SectionName("Description")].ShouldBe("- **F-1** (open, dev, design-gap): A flag.");
        (await _vault.Reader().GetSectionsAsync(Id("AW-US-1-F9"), [new("Description")], Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Query_returns_note_hits_and_embedded_children_filtered_once_each()
    {
        _vault.Add("AW-US-1", LegacyStory, "v3")
            .Add("AW-US-1-T2", Task("AW-US-1", "backlog"))
            .Add("AW-US-2", Notes.Typed("story", "backlog"))
            .Add("AW-US-2-T1", Task("AW-US-2", "done"));

        var items = await _vault.Reader().QueryAsync(new FieldEquals<WorkItem>(WorkItemFields.Status, "backlog"), Ct).ToListAsync(Ct);

        items.Select(i => i.Value.Id.Value).ShouldBe(["AW-US-1-T2", "AW-US-2"], ignoreOrder: true);
        items.Single(i => i.Value.Id.Value == "AW-US-1-T2").Token.ShouldBe(new ConcurrencyToken("v3"));
        _vault.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task Query_by_type_and_parent_includes_legacy_items()
    {
        _vault.Add("AW-US-1", LegacyStory).Add("AW-US-1-T7", Task("AW-US-1")).Add("AW-US-2-T1", Task("AW-US-2"));

        var spec = new And<WorkItem>(new FieldEquals<WorkItem>(WorkItemFields.Type, "task"), WorkItemQuery.ChildOf(Id("AW-US-1")));
        var items = await _vault.Reader().QueryAsync(spec, Ct).ToListAsync(Ct);

        items.Select(i => i.Value.Id.Value).ShouldBe(["AW-US-1-T1", "AW-US-1-T2", "AW-US-1-T7"], ignoreOrder: true);
    }

    // TP-79: every parent value counts, so neither parent loses the child or reports its link bullet as unparseable.
    [Fact]
    public async Task List_valued_parent_is_a_child_of_every_listed_parent()
    {
        const string halfMigrated = "---\ntitle: Half migrated\nstatus: architected\n---\n## Tasks\n\n- [[AW-US-1-T9]]\n";
        _vault.Add("AW-US-1", halfMigrated)
            .Add("AW-US-2", Notes.Typed("story", "backlog"))
            .Add("AW-US-1-T9", Notes.Typed("task", "backlog", "parent:\n  - \"[[AW-US-2]]\"\n  - \"[[AW-US-1]]\""));
        var reader = _vault.Reader();

        var legacy = (await reader.GetAsync(Id("AW-US-1"), Ct)).ShouldNotBeNull();
        var typed = (await reader.GetAsync(Id("AW-US-2"), Ct)).ShouldNotBeNull();
        var queried = await reader.QueryAsync(WorkItemQuery.ChildOf(Id("AW-US-2")), Ct).ToListAsync(Ct);

        legacy.Value.Relations.ShouldContain(new Relation(RelationKind.Child, Id("AW-US-1-T9")));
        legacy.Store.Blocking.ShouldBeEmpty();
        typed.Value.Relations.ShouldContain(new Relation(RelationKind.Child, Id("AW-US-1-T9")));
        queried.ShouldHaveSingleItem().Value.Id.ShouldBe(Id("AW-US-1-T9"));
    }

    // Too deep to parse as a whole, but its wikilinks still name the parent: no child lost, no one else warned.
    [Theory]
    [InlineData(65, 0)]
    [InlineData(5_000, 1)]
    [InlineData(100_000, 2)]
    public async Task Parent_value_nested_past_the_limit_still_links_its_child(int depth, int seed)
    {
        _vault.Add("AW-US-2", Notes.Typed("story", "backlog")).Add("AW-US-2-T1", Task("AW-US-2")).Add("AW-US-3", Notes.Typed("story", "backlog"));
        _vault.RawHits.Add((_vault.Path("AW-US-2-T2"), DeepJson.Nested(depth, seed, "[[AW-US-2]]")));
        var reader = _vault.Reader();

        var read = (await reader.GetAsync(Id("AW-US-2"), Ct)).ShouldNotBeNull();
        var queried = await reader.QueryAsync(new FieldEquals<WorkItem>(WorkItemFields.Status, "backlog"), Ct).ToListAsync(Ct);

        read.Value.Relations.ShouldBe([new Relation(RelationKind.Child, Id("AW-US-2-T1")), new Relation(RelationKind.Child, Id("AW-US-2-T2"))], ignoreOrder: true);
        read.Store.Warnings.ShouldBeEmpty();
        queried.Select(i => i.Value.Id.Value).ShouldBe(["AW-US-2", "AW-US-2-T1", "AW-US-3"], ignoreOrder: true);
        queried.ShouldAllBe(i => i.Store.Warnings.Count == 0);
    }

    [Fact]
    public async Task Get_rereads_the_parent_only_when_it_could_embed_the_child()
    {
        _vault.Add("AW-US-2", Notes.Typed("story", "backlog")).Add("AW-X-5", Task("AW-US-2"));

        (await _vault.Reader().GetAsync(Id("AW-X-5"), Ct)).ShouldNotBeNull();

        _vault.Handler.Requests.Where(r => r.Method == HttpMethod.Get).Select(r => Uri.UnescapeDataString(r.Uri.AbsolutePath))
            .ShouldAllBe(p => p == "/vault/notes/AW-X-5.md");
    }

    [Fact]
    public async Task Declared_relation_kinds_are_read_and_queryable()
    {
        _vault.Reading.RelationKinds.Add("supersedes");
        _vault.Add("AW-US-2", Notes.Typed("story", "backlog", "supersedes: \"[[AW-US-1]]\"\nup: \"[[AW-US-1]]\""));
        var reader = _vault.Reader();
        var spec = new RelationTo(new RelationKind("supersedes"), Id("AW-US-1"));

        var items = await reader.QueryAsync(spec, Ct).ToListAsync(Ct);

        items.ShouldHaveSingleItem().Value.Relations.ShouldBe([new Relation(new RelationKind("supersedes"), Id("AW-US-1"))]);
        reader.Capabilities.Check(new RelationTo(new RelationKind("up"), Id("AW-US-1"))).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.NotSupported);
    }

    [Theory]
    [InlineData("notes")]
    [InlineData("")]
    public async Task Hits_not_directly_in_the_notes_folder_are_dropped(string folder)
    {
        var vault = new FakeVault(folder);
        vault.Add("AW-US-2", Notes.Typed("story", "backlog"));
        var prefix = folder.Length == 0 ? "" : folder + "/";
        vault.AddPath($"{prefix}sub/AW-US-3.md", Notes.Typed("story", "backlog"));
        vault.AddPath($"{vault.Options.TempFolder}/638000000000000000-abc.md", Notes.Typed("story", "backlog"));
        vault.AddPath("elsewhere/AW-US-4.md", Notes.Typed("story", "backlog"));
        vault.ExtraHits.AddRange([$"{prefix}../x.md", $"{prefix}a/b.md", $"{prefix}AW-US-5.txt", $"{prefix}c:d.md"]);

        var items = await vault.Reader().QueryAsync(new FieldEquals<WorkItem>(WorkItemFields.Status, "backlog"), Ct).ToListAsync(Ct);

        items.ShouldHaveSingleItem().Value.Id.ShouldBe(Id("AW-US-2"));
        vault.Handler.Requests.Where(r => r.Method == HttpMethod.Get).Select(r => Uri.UnescapeDataString(r.Uri.AbsolutePath))
            .ShouldAllBe(p => p == $"/vault/{prefix}AW-US-2.md");
    }

    [Fact]
    public async Task Unsupported_query_fails_before_any_request()
    {
        var spec = new RelationTo(RelationKind.DependsOn, Id("X-1"), hops: 2);

        await Should.ThrowAsync<NotSupportedException>(async () => await _vault.Reader().QueryAsync(spec, Ct).ToListAsync(Ct));

        _vault.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public void Capabilities_cover_typed_fields_and_configured_sections()
    {
        _vault.Reading.QueryableSections.Add("Test Plan");
        var capabilities = _vault.Reader().Capabilities;

        capabilities.Check(new And<WorkItem>(
            new FieldEquals<WorkItem>(WorkItemFields.Type, "task"),
            WorkItemQuery.ChildOf(Id("AW-US-1")),
            new FieldIn<WorkItem>(WorkItemFields.Owner, ["dev-1"]),
            new TagContains("mcp"),
            new RelationTo(RelationKind.References, Id("AW-1")),
            SectionMatches.Create(new SectionName("Test Plan"), "TP").ShouldBeOfType<Outcome<SectionMatches>.Ok>().Value)).ShouldBeEmpty();
        capabilities.Check(SectionMatches.Create(new SectionName("Other"), "x").ShouldBeOfType<Outcome<SectionMatches>.Ok>().Value)
            .ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.NotSupported);
    }
    public static TheoryData<string> TransportFailures => ["refused", "dns", "tls", "timeout", "401", "403", "500"];

    private static FakeObsidianHandler Failing(string failure) => new((_, _) => failure switch
    {
        "refused" => throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused (obsidian.test:27124)"),
        "dns" => throw new HttpRequestException(HttpRequestError.NameResolutionError, "No such host: obsidian.test"),
        "tls" => throw new HttpRequestException("SSL failed", new AuthenticationException("Remote certificate rejected")),
        "timeout" => throw new TimeoutException("Obsidian GET https://obsidian.test/vault/notes/AW-US-1.md exceeded 00:00:05."),
        _ => System.Threading.Tasks.Task.FromResult(FakeObsidianHandler.Response((HttpStatusCode)int.Parse(failure, System.Globalization.CultureInfo.InvariantCulture))),
    });

    // The store being down is not a server bug: every read surfaces the Domain's store-unavailable exception, keeping the cause as inner.
    [Theory]
    [MemberData(nameof(TransportFailures))]
    public async Task Transport_failure_on_any_read_is_store_unavailable(string failure)
    {
        var reader = _vault.Reader(Failing(failure));

        (await Should.ThrowAsync<StoreUnavailableException>(() => reader.GetAsync(Id("AW-US-1"), Ct))).InnerException.ShouldNotBeNull();
        await Should.ThrowAsync<StoreUnavailableException>(() => reader.GetSectionsAsync(Id("AW-US-1"), [new SectionName("Notes")], Ct));
        await Should.ThrowAsync<StoreUnavailableException>(
            async () => await reader.QueryAsync(new FieldEquals<WorkItem>(WorkItemFields.Status, "backlog"), Ct).ToListAsync(Ct));
    }
}
