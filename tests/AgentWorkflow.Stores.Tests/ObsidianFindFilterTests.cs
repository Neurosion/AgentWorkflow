using Shouldly;
namespace AgentWorkflow.Stores.Tests;

// Find answers an ItemFilter from app.metadataCache in the script: one eval, note text read only for the notes that may match.
public sealed class ObsidianFindFilterTests : ObsidianRigBase
{
    private const int VaultSize = 780;

    // VaultSize notes, batch 100 (8 pages unfiltered): states cycle a/b/c, type story|task, every tenth a child of P-1 as `[[P-1]]`.
    private (ObsidianStore Store, JintObsidianRunner Runner) Vault(int notes = VaultSize, JintObsidianRunner? runner = null)
    {
        runner ??= new JintObsidianRunner();
        for (var i = 0; i < notes; i++)
        {
            var parent = i % 10 == 0 ? "parent: \"[[P-1]]\"\n" : "";
            runner.Edit($"{Folder}/n{i:D4}.md", $"---\nstate: {"abc"[i % 3]}\ntype: {(i % 2 == 0 ? "story" : "task")}\n{parent}n: {i}\n---\nbody {i}\n");
        }
        runner.Edit($"{Folder}/z-odd.md", "---\nstate: rare\ntype: spike\n---\n");
        return (ObsidianStore.OverCli(runner, new ObsidianStoreOptions(Folder), Clock), runner);
    }

    private static int Reads(JintObsidianRunner runner, Func<Task> act)
    {
        var reads = 0;
        runner.Hook = (op, _) => { if (op == "read") reads++; };
        act().GetAwaiter().GetResult();
        runner.Hook = null;
        return reads;
    }

    [Fact]
    public async Task A_filter_matching_nothing_costs_one_eval_and_reads_no_note()
    {
        var (store, runner) = Vault();
        IReadOnlyList<ItemSnapshot> found = [];

        var reads = Reads(runner, async () => found = await store.Find(new ItemFilter(["none"]), Ct));

        found.ShouldBeEmpty();
        runner.Codes.Count.ShouldBe(1);
        reads.ShouldBe(0);
    }

    [Fact]
    public async Task A_filter_reads_text_only_for_the_notes_it_returns()
    {
        var (store, runner) = Vault();
        IReadOnlyList<ItemSnapshot> found = [];

        var reads = Reads(runner, async () => found = await store.Find(new ItemFilter(["rare"]), Ct));

        found.Single().Id.ShouldBe("z-odd");
        found.Single().Fields["type"].ShouldBe("spike");
        runner.Codes.Count.ShouldBe(1);
        reads.ShouldBe(1);
    }

    [Fact]
    public async Task A_parent_stored_as_a_wiki_link_matches_a_filter_on_the_id_in_one_eval()
    {
        var (store, runner) = Vault();

        var found = await store.Find(new ItemFilter(Fields: Dict((HierarchyFields.Parent, "P-1"))), Ct);

        found.Count.ShouldBe(78);
        found.ShouldAllBe(i => (string)i.Fields[HierarchyFields.Parent]! == "P-1");
        runner.Codes.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_filter_matching_more_than_a_batch_pages_over_the_matches_only()
    {
        var (store, runner) = Vault();

        var found = await store.Find(new ItemFilter(["a"], Dict(("type", "story"))), Ct);

        found.Count.ShouldBe(130);
        runner.Codes.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_presence_filter_costs_one_eval_and_reads_only_the_notes_holding_the_field()
    {
        var (store, runner) = Vault();
        runner.Edit($"{Folder}/n0007.md", "---\nstate: b\nlease-expires: 2026-01-01T00:00:00Z\n---\n");
        runner.Edit($"{Folder}/n0300.md", "---\nstate: a\nlease-expires:\n---\n");
        runner.Index();
        IReadOnlyList<ItemSnapshot> found = [];

        var reads = Reads(runner, async () => found = await store.Find(new ItemFilter(Present: [LeaseFields.Expires]), Ct));

        found.Select(i => i.Id).ShouldBe(["n0007"]);
        runner.Codes.Count.ShouldBe(1);
        reads.ShouldBe(1);
    }

    [Fact]
    public async Task A_lease_another_server_wrote_that_the_cache_has_not_seen_is_still_found()
    {
        var (store, runner) = NewStore();
        var item = await Seed(store, "a", "claimed");
        runner.Index();
        (await store.Find(new ItemFilter(Present: [LeaseFields.Expires]), Ct)).ShouldBeEmpty();
        var (other, _) = NewStore(runner: runner);
        runner.CacheLags = true;

        (await other.Apply("a", item.Token, [new SetField(LeaseFields.Expires, "2026-01-01T00:00:00Z")], Ct)).IsOk.ShouldBeTrue();

        (await store.Find(new ItemFilter(Present: [LeaseFields.Expires]), Ct)).Single().Id.ShouldBe("a");
    }

    [Fact]
    public async Task An_unfiltered_find_still_pages_the_folder()
    {
        var (store, runner) = Vault();

        (await store.Find(new ItemFilter(), Ct)).Count.ShouldBe(VaultSize + 1);

        runner.Codes.Count.ShouldBe(8);
    }

    public static TheoryData<string> Filters() =>
    [
        "state=a", "state=a,b", "state=rare", "type=story", "type=task;state=c", "parent=P-1", "parent=[[P-1]]", "parent=P-1;state=b",
        "n=7", "n=7s", "type=", "missing=x", "state=1", "state=true", "flag=yes", "date=2026-01-01", "quoted=007", "link=X", "state=none",
        "+lease", "+type", "+missing", "+link", "+lease;state=a", "+lease;+flag", "+n;type=story",
    ];

    // Today's C#-side filtering is the oracle: the same filter over the decoded unfiltered listing.
    [Theory]
    [MemberData(nameof(Filters))]
    public async Task Filter_results_equal_filtering_the_whole_listing(string spec)
    {
        var (store, runner) = Vault(60);
        runner.Edit($"{Folder}/e1.md", "---\nstate: 1\nflag: yes\ndate: 2026-01-01\nquoted: \"007\"\nlink: \"[[X|alias]]\"\n---\n");
        runner.Edit($"{Folder}/e2.md", "---\nstate: true\ntype: \"\"\nn: 7s\nlink: [[X]]\n---\n");
        runner.Edit($"{Folder}/e3.md", "---\n\"state\": 'a'\ntype: \"story\"\n\"flag\": \"yes\"\nlink: \"[[ X#h ]]\"\n---\n");
        runner.Edit($"{Folder}/e4.md", "---\nstate: [a]\n---\n");
        runner.Edit($"{Folder}/e5.md", "no frontmatter");
        runner.Edit($"{Folder}/e6.md", "---\nstate: a\nlease: 2026-01-01T00:00:00Z\nflag: yes\n---\n");
        runner.Edit($"{Folder}/e7.md", "---\nstate: a\nlease:\n---\n");
        runner.Edit($"{Folder}/e8.md", "---\nstate: a\nlease: ''\n---\n");
        runner.Edit($"{Folder}/e9.md", "---\nstate: b\nlease: ~\n---\n");
        runner.Edit($"{Folder}/e10.md", "---\nstate: a\nlease: 0\n---\n");
        var filter = Parse(spec);
        var all = await store.Find(new ItemFilter(), Ct);

        var found = await store.Find(filter, Ct);

        found.Select(i => i.Id).ShouldBe(ItemFilterMatch.Select(all, filter).Select(i => i.Id), spec);
    }

    // Obsidian's YAML parser types some scalars differently from YamlDotNet: a non-string frontmatter value never excludes a note.
    [Fact]
    public async Task Frontmatter_typed_differently_by_obsidian_falls_back_to_the_note_text()
    {
        var (store, runner) = NewStore();
        await Seed(store, "a", "1.0", ("type", "on"));
        runner.ParsesFrontmatterAs($"{Folder}/a.md", "{\"state\":1,\"type\":true}");

        (await store.Find(new ItemFilter(["1.0"], Dict(("type", "on"))), Ct)).Single().Id.ShouldBe("a");
    }

    [Fact]
    public async Task A_note_written_before_the_cache_reindexes_is_read_from_its_text()
    {
        var (store, runner) = NewStore();
        var item = await Seed(store, "a", "old");
        runner.CacheLags = true;

        await store.Apply("a", item.Token, [new SetState("new")], Ct);

        (await store.Find(new ItemFilter(["new"]), Ct)).Single().State.ShouldBe("new");
        (await store.Find(new ItemFilter(["old"]), Ct)).ShouldBeEmpty();
    }

    // The write marks the note in the app, so a cache entry that still agrees with a not yet refreshed file stat is not trusted.
    [Fact]
    public async Task A_write_the_file_stat_does_not_show_yet_is_still_read_from_text()
    {
        var (store, runner) = NewStore();
        var item = await Seed(store, "a", "old");
        runner.CacheLags = true;
        runner.StatLags = true;

        await store.Apply("a", item.Token, [new SetState("new")], Ct);

        (await store.Find(new ItemFilter(["new"]), Ct)).Single().State.ShouldBe("new");
    }

    [Fact]
    public async Task Once_the_cache_catches_up_with_a_write_the_note_is_filtered_without_its_text()
    {
        var (store, runner) = NewStore();
        var item = await Seed(store, "a", "old");
        await store.Apply("a", item.Token, [new SetState("new")], Ct);
        (await store.Find(new ItemFilter(["new"]), Ct)).Count.ShouldBe(1);

        Reads(runner, async () => await store.Find(new ItemFilter(["old"]), Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task An_external_edit_the_cache_has_not_seen_is_read_from_text()
    {
        var (store, runner) = NewStore();
        await Seed(store, "a", "old");
        runner.CacheLags = true;

        runner.Edit($"{Folder}/a.md", "---\nstate: new\n---\n");

        (await store.Find(new ItemFilter(["new"]), Ct)).Single().Id.ShouldBe("a");
    }

    [Fact]
    public async Task Without_a_metadata_cache_every_note_is_read_and_the_result_is_the_same()
    {
        var (store, _) = Vault(30, new JintObsidianRunner(metadataCache: false));

        (await store.Find(new ItemFilter(["b"]), Ct)).Select(i => i.Id).ShouldBe(Enumerable.Range(0, 30).Where(i => i % 3 == 1).Select(i => $"n{i:D4}"));
    }

    [Fact]
    public async Task A_filter_on_a_body_part_is_not_narrowed_by_the_frontmatter()
    {
        var (store, _) = NewStore();
        store.Place(TestParts.Layout(TestParts.Section("notes", "Notes"))).IsOk.ShouldBeTrue();
        await Seed(store, "a", "s", ("notes", "hello"));

        (await store.Find(new ItemFilter(Fields: Dict(("notes", "hello"))), Ct)).Single().Id.ShouldBe("a");
    }

    [Fact]
    public async Task A_failed_filtered_listing_throws_rather_than_return_an_empty_list()
    {
        var calls = 0;
        var runner = new JintObsidianRunner();
        for (var i = 0; i < 250; i++) runner.Edit($"{Folder}/n{i:D4}.md", "---\nstate: s\n---\n");
        var store = ObsidianStore.OverCli(new FailingSecondCall(runner, () => ++calls), new ObsidianStoreOptions(Folder), Clock);

        (await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Find(new ItemFilter(["s"]), Ct))).Violation.Code.ShouldBe("obsidian-no-output");
    }

    private sealed class FailingSecondCall(IObsidianRunner inner, Func<int> count) : IObsidianRunner
    {
        public Task<Outcome<string>> Eval(string code, CancellationToken ct = default) =>
            count() == 2 ? Task.FromResult(Outcome<string>.Fail("obsidian-no-output", "")) : inner.Eval(code, ct);
    }

    // "k=v;k2=v2;+k3"; `state` takes a comma list, `+k` requires field k to be present.
    private static ItemFilter Parse(string spec)
    {
        List<string>? states = null;
        var fields = new Dictionary<string, object?>();
        var present = new List<string>();
        foreach (var part in spec.Split(';'))
        {
            if (part.StartsWith('+')) { present.Add(part[1..]); continue; }
            var (key, value) = (part[..part.IndexOf('=')], part[(part.IndexOf('=') + 1)..]);
            if (key == "state") states = [.. value.Split(',')];
            else fields[key] = value;
        }
        return new ItemFilter(states, fields.Count == 0 ? null : fields, present.Count == 0 ? null : present);
    }
}
