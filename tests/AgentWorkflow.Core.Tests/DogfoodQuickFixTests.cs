using Shouldly;
namespace AgentWorkflow.Core.Tests;

// samples/agentworkflow.workflow.yaml: the quick-fix path of a story, on a real git repo with the sample catalog. Only lint, build and run-tests are
// stand-ins: each appends its name to calls.log, prints a test total for run-tests' output check and fails while a committed <name>.broken sits in the worktree.
public sealed class DogfoodQuickFixTests : IDisposable
{
    private const string Filter = "FullyQualifiedName~Quick";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static List<object?> L(params object?[] items) => [.. items];

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "aw-quick-" + Guid.NewGuid().ToString("N"));
    private InMemoryStateStore _store = new();
    private PlanningEngine _engine = null!;
    private CombinedDefinition _def = null!;

    private string Repo => Path.Combine(_root, "repo");

    private string Worktree => Path.Combine(Repo, "agents", "worktrees", "S-1");

    private string Calls => Path.Combine(_root, "calls.log");

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private static string Samples()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "samples", "features"))) return Path.Combine(d.FullName, "samples");
        throw new DirectoryNotFoundException("samples not found above the test binary");
    }

    private static string Git(string dir, params string[] args)
    {
        var (exit, output, error) = ReviewCheckoutCleanupTests.Run("git", dir, args);
        exit.ShouldBe(0, error);
        return output;
    }

    private static string Stub(string name, string extra = "") =>
        "      name: git\n"
        + "      args: [-C, \"{worktree}\", -c, 'alias.stub=!f() { echo \"total: 1\"; echo \"$1 $3\" >> \"$2\"; test ! -f \"$1.broken\"; }; f', stub, "
        + name + ", \"{repo}/../calls.log\"" + extra + "]";

    private static string Stubbed(string catalog)
    {
        var text = catalog.ReplaceLineEndings("\n");
        foreach (var (real, stub) in new[]
        {
            ("      name: dotnet\n      args: [format, --verify-no-changes]", Stub("lint")),
            ("      name: dotnet\n      args: [build, --nologo, -warnaserror]", Stub("build")),
            ("      name: dotnet\n      args:\n        - test\n        - {if: filter, args: [--filter, \"{filter}\", \"-p:VSTestCLIRunSettings=xUnit.DiagnosticMessages=true\", \"-p:VSTestLogger=console%3Bverbosity=normal\"]}\n"
                + "        - {unless: filter, args: [\"-p:VSTestCLIRunSettings=RunConfiguration.TreatNoTestsAsError=true\"]}", Stub("run-tests", ", {if: filter, args: [\"{filter}\"]}")),
        })
        {
            text.ShouldContain(real);
            text = text.Replace(real, stub, StringComparison.Ordinal);
        }

        return text;
    }

    private void World(HostLayout? host = null, Func<string, string>? edit = null)
    {
        Directory.CreateDirectory(Repo);
        Git(Repo, "init", "-q", "-b", "main");
        Git(Repo, "config", "user.name", "t");
        Git(Repo, "config", "user.email", "t@example.com");
        Git(Repo, "config", "commit.gpgsign", "false");
        ReviewCheckoutCleanupTests.CopyCleanupKit(Repo);

        var clock = new FixedClock();
        var catalog = SampleRepo.Catalog(host ?? new HostLayout(Repo), text => edit is null ? Stubbed(text) : edit(Stubbed(text)));
        var loaded = new ProductYamlLoader(
            [catalog, new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
             new LeaseCommands(clock), new ActivityCriteriaCommands(clock), new LinkCommands(), new ScopeCommands(),
             new HierarchyCommands(), new GateCommands()],
            schemaRoot: Samples()).LoadCombined(SampleRepo.WithoutFindingFixGate(File.ReadAllText(Path.Combine(Samples(), "agentworkflow.workflow.yaml"))));
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        _def = loaded.Value!;
        _store = new InMemoryStateStore();
        _engine = EngineRig.Create(_store, _def.Registry, _def.Actions, _def.ToEngineOptions(clock));
    }

    private void Story(string state = "backlog", params (string, object?)[] fields)
    {
        var all = D((HierarchyFields.Type, "story"), ("title", "T"), ("description", "small"), ("criteria", L(D(("id", "AC1"), ("text", "done")))));
        foreach (var (key, value) in fields)
            if (value is null) all.Remove(key);
            else all[key] = value;
        _store.Seed(new ItemSnapshot("S-1", state, all, 0));
    }

    private void Child(string id, string type, string state, string parent = "S-1") =>
        _store.Seed(new ItemSnapshot(id, state, D((HierarchyFields.Type, type), (HierarchyFields.Parent, parent), ("title", id)), 0));

    private async Task<ItemSnapshot> Item(string id = "S-1") => (await _store.Get(id, Ct))!;

    private Task<Outcome<FireResult>> Fire(string trigger, string role, object? output = null, string id = "S-1", string actor = "a") =>
        _engine.Fire(new Event("submit", id, role, D(("trigger", trigger), ("actor", actor), ("output", output ?? (trigger == "submitted" ? D() : null)))), Ct);

    private async Task<FireResult> Do(string trigger, string role, object? output = null, string id = "S-1", string actor = "a")
    {
        var result = await Fire(trigger, role, output, id, actor);
        result.IsOk.ShouldBeTrue($"{trigger} on {id}: {result.Violation?.Code}: {result.Violation?.Message}");
        return result.Value!;
    }

    private async Task<Violation> Refused(string trigger, string role, object? output = null, string id = "S-1", string actor = "a")
    {
        var before = await Snapshot();
        var result = await Fire(trigger, role, output, id, actor);
        result.IsOk.ShouldBeFalse($"{trigger} on {id} by {role} was accepted");
        (await Snapshot()).ShouldBe(before, "a refusal writes nothing");
        return result.Violation!;
    }

    // Every item with its state and token: any write changes it.
    private async Task<List<string>> Snapshot() =>
        [.. (await _store.Find(new ItemFilter(), Ct)).Select(i => $"{i.Id} {i.State} {i.Token}").Order(StringComparer.Ordinal)];

    private static Dictionary<string, object?> Reviews(string suffix = "") => D(("items", L(
        D(("type", "code-review"), ("key", "cr" + suffix), ("title", "Code")),
        D(("type", "security-review"), ("key", "sr" + suffix), ("title", "Security")))));

    private static Dictionary<string, object?> Filing(params (string, object?)[] changes)
    {
        var output = Reviews();
        output["scope"] = L("src/A/**", "*.broken");
        output["test-filter"] = Filter;
        foreach (var (key, value) in changes)
            if (value is null) output.Remove(key);
            else output[key] = value;
        return output;
    }

    private static Dictionary<string, object?> Clean() => D(("outcome", "clean"), ("met", L("AC1")), ("unmet", L()), ("findings", L()));

    private static Dictionary<string, object?> SpecFindings() =>
        D(("outcome", "findings"), ("met", L()), ("unmet", L("AC1")), ("unmet-reasons", D(("AC1", "no"))), ("findings", L(D(("title", "big"), ("text", "needs a design")))));

    private static Dictionary<string, object?> ReviewFindings() =>
        D(("outcome", "findings"), ("met", L()), ("unmet", L("AC1")), ("unmet-reasons", D(("AC1", "no"))), ("findings", L(D(("title", "bug")))));

    private static Dictionary<string, object?> Risk(string reason = "touches auth") =>
        D(("items", L(D(("type", "decision"), ("key", "risk"), ("title", "Risk"), ("description", reason)))));

    private async Task ToFitReview()
    {
        Story();
        await Do("quick-fix-filed", "architect", Filing());
    }

    private async Task ToQuickReady()
    {
        await ToFitReview();
        await Do("claim", "spec-reviewer");
        await Do("approved", "spec-reviewer", Clean());
    }

    private void Commit(string file, string text = "work")
    {
        var path = Path.Combine(Worktree, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        Git(Worktree, "add", "-A");
        Git(Worktree, "commit", "-q", "-m", file);
    }

    private async Task ToInReview()
    {
        await ToQuickReady();
        await Do("claim", "dev");
        Commit("src/A/x.cs");
        await Do("submitted", "dev");
    }

    private async Task PassReviews(string suffix = "")
    {
        foreach (var (id, role) in new[] { ("S-1.cr" + suffix, "code-reviewer"), ("S-1.sr" + suffix, "security-reviewer") })
        {
            await Do("claim", role, id: id);
            await Do("approved", role, Clean(), id);
        }
    }

    private async Task ToMerging()
    {
        await ToInReview();
        await PassReviews();
        await Do("approved", "human");
        await Do("claim", "dev");
    }

    private string[] Logged() => File.Exists(Calls) ? [.. File.ReadAllLines(Calls).Select(l => l.Trim())] : [];

    private static string[] Checks => ["lint", "build", "run-tests " + Filter];

    [Theory]
    [InlineData("architect")]
    [InlineData("human")]
    public async Task Filing_a_quick_fix_moves_the_story_to_fit_review_with_its_reviews(string role)
    {
        World();
        Story();

        await Do("quick-fix-filed", role, Filing());

        var story = await Item();
        story.State.ShouldBe("fit-review");
        story.Fields["test-filter"].ShouldBe(Filter);
        (await Item("S-1.cr")).State.ShouldBe("pending");
        (await Item("S-1.sr")).State.ShouldBe("pending");
    }

    [Fact]
    public async Task A_quick_fix_reaches_done_without_a_planning_stage_and_lands_its_own_branch()
    {
        World();
        await ToInReview();
        await PassReviews();
        await Do("approved", "human");
        await Do("claim", "dev");
        File.Delete(Calls);

        var landed = await Do("quick-landed", "dev");

        landed.AfterFailures.ShouldBeEmpty();
        (await Item()).State.ShouldBe("done");
        // The landing runs the full suite: no filter.
        Logged().ShouldBe(["lint", "build", "run-tests"]);
        File.ReadAllText(Path.Combine(Repo, "src", "A", "x.cs")).ShouldBe("work");
        Directory.Exists(Worktree).ShouldBeFalse();
        Git(Repo, "branch", "--list", "task/S-1").ShouldBeEmpty();
        var states = (await Item()).Read<TransitionLog>().Value!.Entries.Select(e => e.To).Distinct();
        states.ShouldBe(["fit-review", "quick-ready", "in-review", "merging", "done"], ignoreOrder: true);
    }

    [Theory]
    [InlineData("description", "Description")]
    [InlineData("criteria", "criteria")]
    [InlineData("empty-criteria", "criteria")]
    [InlineData("scope", "scope")]
    [InlineData("test-filter", "test-filter")]
    [InlineData("all", "Description,criteria,scope,test-filter")]
    public async Task A_filing_missing_parts_is_refused_naming_every_one(string missing, string named)
    {
        World();
        var all = missing == "all";
        var fields = new List<(string, object?)>();
        if (all || missing == "description") fields.Add(("description", null));
        if (all || missing == "criteria") fields.Add(("criteria", null));
        if (missing == "empty-criteria") fields.Add(("criteria", L()));
        Story("backlog", [.. fields]);
        var changes = new List<(string, object?)>();
        if (all || missing == "scope") changes.Add(("scope", null));
        if (all || missing == "test-filter") changes.Add(("test-filter", null));

        var refused = await Refused("quick-fix-filed", "architect", Filing([.. changes]));

        foreach (var name in named.Split(',')) refused.Message.ShouldContain(name);
        (await Item()).State.ShouldBe("backlog");
    }

    public static TheoryData<string, object?, string> BadFilings => new()
    {
        { "scope", L(), "scope" },
        { "scope", L("/etc/x"), "scope" },
        { "scope", L("src/../../x"), "scope" },
        { "scope", L("  "), "scope" },
        { "test-filter", "", "test-filter" },
        { "test-filter", new string('a', 201), "test-filter" },
        { "test-filter", "a b", "test-filter" },
        { "test-filter", "a;b", "test-filter" },
        { "test-filter", "a$b", "test-filter" },
        { "test-filter", "a\"b", "test-filter" },
        { "test-filter", "a`b", "test-filter" },
        { "test-filter", "ab\n", "test-filter" },
        { "items", null, "items" },
        { "items", L(D(("type", "security-review"), ("title", "S"))), "code-review" },
        { "items", L(D(("type", "code-review"), ("title", "C"))), "security-review" },
    };

    [Theory]
    [MemberData(nameof(BadFilings))]
    public async Task A_filing_with_bad_input_is_refused_naming_it(string key, object? value, string named)
    {
        World();
        Story();

        var refused = await Refused("quick-fix-filed", "architect", Filing((key, value)));

        refused.Message.ShouldContain(named);
    }

    [Fact]
    public async Task A_test_filter_of_exactly_200_characters_is_accepted()
    {
        World();
        Story();

        await Do("quick-fix-filed", "architect", Filing(("test-filter", new string('a', 200))));
    }

    [Theory]
    [InlineData("dev")]
    [InlineData("qa")]
    [InlineData("business-analyst")]
    [InlineData("spec-reviewer")]
    [InlineData("code-reviewer")]
    public async Task Only_the_architect_or_a_human_files_a_quick_fix(string role)
    {
        World();
        Story();

        await Refused("quick-fix-filed", role, Filing());
    }

    [Fact]
    public async Task A_story_another_actor_holds_is_not_filed_as_a_quick_fix()
    {
        World();
        Story();
        await Do("claim", "business-analyst", actor: "ba");

        await Refused("quick-fix-filed", "architect", Filing());
    }

    [Fact]
    public async Task Fit_review_reads_the_quick_parts_covers_every_criterion_and_approves_into_quick_ready()
    {
        World();
        await ToFitReview();
        await Refused("claim", "dev");
        await Refused("claim", "architect");
        await Do("claim", "spec-reviewer");

        var withFindings = SpecFindings();
        await Refused("approved", "spec-reviewer", withFindings);
        var uncovered = D(("outcome", "clean"), ("met", L()), ("unmet", L()), ("findings", L()));
        var gap = await Refused("approved", "spec-reviewer", uncovered);
        gap.Message.ShouldContain("review-valid");
        await Do("approved", "spec-reviewer", Clean());

        (await Item()).State.ShouldBe("quick-ready");
        _def.Reads!.Stages["story"]["fit-review"].Parts.ShouldBe(["description", "criteria", "scope", "test-filter"]);
    }

    [Fact]
    public async Task Escalating_at_fit_review_returns_the_same_story_to_the_full_path_which_files_fresh_reviews()
    {
        World();
        await ToFitReview();
        await Do("claim", "spec-reviewer");
        await Refused("escalated-to-story", "spec-reviewer", Clean());

        await Do("escalated-to-story", "spec-reviewer", SpecFindings());

        var story = await Item();
        story.State.ShouldBe("backlog");
        story.Fields["description"].ShouldBe("small");
        story.Fields["test-filter"].ShouldBe(Filter);
        story.Fields.ShouldContainKey("scope");
        story.Fields.ShouldContainKey("criteria");
        (await Item("S-1.cr")).State.ShouldBe("obsolete");
        (await Item("S-1.sr")).State.ShouldBe("obsolete");
        await Refused("claim", "dev");
        await FullPathToDesignReview();
        (await Item("S-1.cr")).State.ShouldBe("obsolete");
        (await Item("S-1.cr2")).State.ShouldBe("pending");
        (await Item("S-1.sr2")).State.ShouldBe("pending");
    }

    private async Task FullPathToDesignReview()
    {
        await Do("claim", "business-analyst");
        await Do("drafted", "business-analyst", D(("description", "big"), ("use-cases", "u"), ("criteria", L(D(("id", "AC1"), ("text", "done"))))));
        await Do("claim", "spec-reviewer");
        await Do("approved", "spec-reviewer", Clean());
        await Do("claim", "architect");
        var items = (List<object?>)Reviews("2")["items"]!;
        items.Add(D(("type", "task"), ("key", "t"), ("title", "Task")));
        await Do("drafted", "architect", D(("technical-direction", "d"), ("items", items)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_builder_escalation_ends_the_open_reviews_and_frees_the_worktree_keeping_the_branch(bool afterRebuild)
    {
        World();
        if (afterRebuild)
        {
            await ToMerging();
            await Do("rebuild", "dev", Reviews("n"));
            await Do("claim", "dev");
        }
        else
        {
            await ToQuickReady();
            await Do("claim", "dev");
            Commit("src/A/x.cs");
        }

        var escalated = await Do("escalated-to-story", "dev");

        escalated.AfterFailures.ShouldBeEmpty();
        (await Item()).State.ShouldBe("backlog");
        Directory.Exists(Worktree).ShouldBeFalse();
        Git(Repo, "branch", "--list", "task/S-1").ShouldNotBeEmpty();
        (await Item("S-1.cr")).State.ShouldBe(afterRebuild ? "passed" : "obsolete");
        if (afterRebuild) (await Item("S-1.crn")).State.ShouldBe("obsolete");
        await FullPathToDesignReview();
        (await Item("S-1.cr2")).State.ShouldBe("pending");
        Child("S-1.done", "task", "done");
        var reviewing = await Item();
        await _store.Apply("S-1", reviewing.Token, [new SetState("in-review")], Ct);
        await Refused("approved", "human");
        await PassReviews("2");
        await Do("approved", "human");
    }

    [Fact]
    public async Task A_dirty_worktree_at_escalation_is_kept_and_reported_while_the_move_stands()
    {
        World();
        await ToQuickReady();
        await Do("claim", "dev");
        File.WriteAllText(Path.Combine(Worktree, "dirty.txt"), "x");

        var escalated = await Do("escalated-to-story", "dev");

        escalated.AfterFailures.ShouldHaveSingleItem().Command.ShouldBe("remove-worktree");
        (await Item()).State.ShouldBe("backlog");
        Directory.Exists(Worktree).ShouldBeTrue();
    }

    [Fact]
    public async Task Rescoping_returns_to_fit_review_replacing_the_scope_and_keeping_an_omitted_filter()
    {
        World();
        await ToQuickReady();
        await Do("claim", "dev");
        await Refused("rescoped", "dev", D(("scope", L())));
        await Refused("rescoped", "spec-reviewer", D(("scope", L("src/B/**"))));

        await Do("rescoped", "dev", D(("scope", L("src/B/**"))));

        var story = await Item();
        story.State.ShouldBe("fit-review");
        ((IEnumerable<object?>)story.Fields["scope"]!).ShouldBe(["src/B/**"]);
        story.Fields["test-filter"].ShouldBe(Filter);
    }

    [Theory]
    [InlineData("rescoped")]
    [InlineData("submitted")]
    [InlineData("escalated-to-story")]
    public async Task Only_the_dev_moves_a_quick_ready_story(string trigger)
    {
        World();
        await ToQuickReady();

        await Refused(trigger, "architect", trigger == "rescoped" ? D(("scope", L("src/B/**"))) : null);
    }

    [Fact]
    public async Task Asking_from_quick_ready_keeps_the_lease()
    {
        World();
        await ToQuickReady();
        await Do("claim", "dev");

        await Do("ask", "dev", D(("items", L(D(("type", "decision"), ("title", "q"))))));

        var story = await Item();
        story.State.ShouldBe("awaiting-decision");
        story.Fields[LeaseFields.ClaimedBy].ShouldBe("a");
    }

    [Fact]
    public async Task The_quick_claim_opens_the_story_worktree_on_its_branch_cut_from_main()
    {
        World();
        await ToQuickReady();
        await Refused("claim", "architect");

        await Do("claim", "dev");

        Git(Worktree, "rev-parse", "--abbrev-ref", "HEAD").ShouldBe("task/S-1");
        Git(Worktree, "rev-parse", "HEAD").ShouldBe(Git(Repo, "rev-parse", "main"));
    }

    [Fact]
    public async Task A_quick_claim_without_a_repo_root_is_refused()
    {
        World(new HostLayout(""));
        Story("quick-ready");

        var refused = await Refused("claim", "dev");

        refused.Message.ShouldContain("which has no value here");
    }

    [Fact]
    public async Task A_quick_claim_whose_worktree_cannot_open_takes_no_lease()
    {
        World();
        Story("quick-ready");
        Directory.CreateDirectory(Worktree);
        File.WriteAllText(Path.Combine(Worktree, "in-the-way"), "x");

        await Refused("claim", "dev");

        (await Item()).Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBeNull();
    }

    [Fact]
    public async Task A_submit_with_a_file_outside_scope_is_refused_naming_it_before_any_check_runs()
    {
        World();
        await ToQuickReady();
        await Do("claim", "dev");
        Commit("src/A/x.cs");
        Commit("src/B/y.cs");

        var refused = await Refused("submitted", "dev");

        refused.Code.ShouldBe("out-of-scope-files");
        refused.Message.ShouldContain("src/B/y.cs");
        refused.Message.ShouldNotContain("src/A/x.cs,");
        Logged().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("rename")]
    public async Task Removing_or_moving_a_file_from_outside_scope_is_refused_naming_the_old_path(string change)
    {
        World();
        Directory.CreateDirectory(Path.Combine(Repo, "src", "B"));
        File.WriteAllText(Path.Combine(Repo, "src", "B", "x.cs"), "old");
        Git(Repo, "add", "-A");
        Git(Repo, "commit", "-q", "-m", "seed");
        await ToQuickReady();
        await Do("claim", "dev");
        if (change == "rename")
        {
            Directory.CreateDirectory(Path.Combine(Worktree, "src", "A"));
            Git(Worktree, "mv", "src/B/x.cs", "src/A/x.cs");
        }
        else Git(Worktree, "rm", "-q", "src/B/x.cs");
        Git(Worktree, "commit", "-q", "-m", change);

        var refused = await Refused("submitted", "dev");

        refused.Message.ShouldContain("src/B/x.cs");
        refused.Message.ShouldNotContain("src/A/x.cs");
    }

    [Fact]
    public async Task A_submit_with_nothing_changed_passes_the_scope_step_and_runs_the_checks_in_order_with_the_filter()
    {
        World();
        await ToQuickReady();
        await Do("claim", "dev");

        await Do("submitted", "dev");

        (await Item()).State.ShouldBe("in-review");
        Logged().ShouldBe(Checks);
    }

    [Theory]
    [InlineData("lint", 1)]
    [InlineData("build", 2)]
    [InlineData("run-tests", 3)]
    public async Task A_failing_check_refuses_the_submit_and_stops_there(string check, int ran)
    {
        World();
        await ToQuickReady();
        await Do("claim", "dev");
        Commit(check + ".broken");

        var refused = await Refused("submitted", "dev");

        refused.Code.ShouldBe("command-failed");
        refused.Message.ShouldContain(check);
        Logged().ShouldBe(Checks.Take(ran));
        (await Item()).State.ShouldBe("quick-ready");
    }

    private void Dirty(string kind)
    {
        switch (kind)
        {
            case "untracked":
                File.WriteAllText(Path.Combine(Worktree, "src", "A", "new.cs"), "x");
                break;
            case "modified":
                File.WriteAllText(Path.Combine(Worktree, "src", "A", "x.cs"), "changed");
                break;
            default:
                File.WriteAllText(Path.Combine(Worktree, "src", "A", "staged.cs"), "x");
                Git(Worktree, "add", "src/A/staged.cs");
                break;
        }
    }

    [Theory]
    [InlineData("untracked", "src/A/new.cs")]
    [InlineData("modified", "src/A/x.cs")]
    [InlineData("staged", "src/A/staged.cs")]
    public async Task A_submit_from_a_worktree_with_uncommitted_files_is_refused_naming_them_before_any_check_runs(string kind, string file)
    {
        World();
        await ToQuickReady();
        await Do("claim", "dev");
        Commit("src/A/x.cs");
        Dirty(kind);

        var refused = await Refused("submitted", "dev");

        refused.Code.ShouldBe("command-failed");
        refused.Message.ShouldContain("worktree-clean");
        refused.Message.ShouldContain(file);
        Logged().ShouldBeEmpty();
        (await Item()).State.ShouldBe("quick-ready");
    }

    [Theory]
    [InlineData("untracked", "src/A/new.cs")]
    [InlineData("modified", "src/A/x.cs")]
    [InlineData("staged", "src/A/staged.cs")]
    public async Task A_landing_from_a_worktree_with_uncommitted_files_is_refused_and_merges_nothing(string kind, string file)
    {
        World();
        await ToMerging();
        File.Delete(Calls);
        var main = Git(Repo, "rev-parse", "main");
        Dirty(kind);

        var refused = await Refused("quick-landed", "dev");

        refused.Message.ShouldContain("worktree-clean");
        refused.Message.ShouldContain(file);
        Logged().ShouldBeEmpty();
        Git(Repo, "rev-parse", "main").ShouldBe(main);
        (await Item()).State.ShouldBe("merging");
    }

    [Fact]
    public async Task Ignored_files_do_not_make_the_worktree_dirty()
    {
        World();
        await ToQuickReady();
        await Do("claim", "dev");
        File.AppendAllText(Path.GetFullPath(Git(Worktree, "rev-parse", "--git-path", "info/exclude").Trim(), Worktree), "*.log\n");
        File.WriteAllText(Path.Combine(Worktree, "noise.log"), "x");

        await Do("submitted", "dev");

        (await Item()).State.ShouldBe("in-review");
    }

    [Fact]
    public async Task A_submit_takes_no_other_key_and_resolves_the_fit_findings()
    {
        World();
        await ToFitReview();
        await Do("claim", "spec-reviewer");
        await Do("escalated-to-story", "spec-reviewer", SpecFindings());
        await Do("quick-fix-filed", "architect", Filing(("items", Reviews("2")["items"])));
        (await Item("S-1.cr2")).State.ShouldBe("pending");
        (await Item("S-1.sr2")).State.ShouldBe("pending");
        await Do("claim", "spec-reviewer");
        await Do("approved", "spec-reviewer", Clean());
        await Do("claim", "dev");
        (await OpenFindings()).ShouldBe(1);

        await Refused("submitted", "dev", D(("extra", "x")));
        await Do("submitted", "dev");

        (await OpenFindings()).ShouldBe(0);
    }

    private async Task<int> OpenFindings() =>
        (await Item()).Read<Activities>().Value!.Items.Count(a => a is { Kind: "review-pass", Outcome: "findings", IsResolved: false });

    [Fact]
    public async Task Answering_a_risk_decision_restarts_the_bounce_count()
    {
        World();
        await ToInReview();
        for (var round = 1; round <= 2; round++) await SendBack();
        await Do("claim", "code-reviewer", id: "S-1.cr");
        await Refused("changes-requested", "code-reviewer", ReviewFindings(), "S-1.cr");
        await Do("risk-raised", "code-reviewer", Risk(), "S-1.cr");
        await Do("answer", "human", D(("answer", "ok")), "S-1.cr.risk");

        await SendBack();
    }

    // One review round on the code review: sent back, then its findings fixed.
    private async Task SendBack()
    {
        await Do("claim", "code-reviewer", id: "S-1.cr");
        var sent = await Do("changes-requested", "code-reviewer", ReviewFindings(), "S-1.cr");
        foreach (var finding in sent.Created!)
        {
            await Do("claim", "dev", id: finding);
            await Do("fixed", "dev", id: finding);
        }
    }

    [Fact]
    public async Task Quick_and_full_stories_share_one_bounce_cap_with_the_same_refusal()
    {
        var results = new List<List<string>>();
        foreach (var quick in new[] { true, false })
        {
            if (quick)
            {
                World();
                await ToInReview();
            }
            else
            {
                _store = new InMemoryStateStore();
                _engine = EngineRig.Create(_store, _def.Registry, _def.Actions, _def.ToEngineOptions(new FixedClock()));
                Story("in-review");
                Child("S-1.t", "task", "done");
                Child("S-1.cr", "code-review", "pending");
            }

            var seen = new List<string>();
            for (var round = 1; round <= 2; round++)
            {
                await Do("claim", "code-reviewer", id: "S-1.cr");
                seen.Add((await Refused("escalated", "code-reviewer", Risk(), "S-1.cr")).Message);
                var sent = await Do("changes-requested", "code-reviewer", ReviewFindings(), "S-1.cr");
                foreach (var finding in sent.Created!)
                {
                    await Do("claim", "dev", id: finding);
                    await Do("fixed", "dev", id: finding);
                }

                (await Item("S-1.cr")).State.ShouldBe("pending");
            }

            await Do("claim", "code-reviewer", id: "S-1.cr");
            seen.Add((await Refused("changes-requested", "code-reviewer", ReviewFindings(), "S-1.cr")).Message);
            await Do("escalated", "code-reviewer", Risk(), "S-1.cr");
            seen.Add((await Item("S-1.cr")).State);
            results.Add(seen);
        }

        results[0].ShouldBe(results[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_quick_landing_needs_every_finding_settled(bool open)
    {
        World();
        await ToMerging();
        Child("F-1", "finding", open ? "open" : "fixed");

        if (open) await Refused("quick-landed", "dev");
        else await Do("quick-landed", "dev");
    }

    [Theory]
    [InlineData("backlog")]
    [InlineData("done")]
    [InlineData("obsolete")]
    public async Task A_story_with_a_task_neither_quick_lands_nor_rebuilds(string state)
    {
        World();
        await ToMerging();
        Child("T-1", "task", state);

        await Refused("quick-landed", "dev");
        await Refused("rebuild", "dev", Reviews("n"));
    }

    [Fact]
    public async Task A_quick_story_cannot_use_the_full_landing_and_needs_the_dev_and_passed_reviews()
    {
        World();
        await ToMerging();

        await Refused("landed", "dev");
        await Refused("quick-landed", "human");
        Child("R-9", "code-review", "pending");
        await Refused("quick-landed", "dev");
    }

    [Theory]
    [InlineData("scope")]
    [InlineData("build")]
    public async Task A_commit_or_breakage_after_the_submit_is_caught_at_landing(string fault)
    {
        World();
        await ToMerging();
        var main = Git(Repo, "rev-parse", "main");
        if (fault == "scope") Commit("src/B/late.cs");
        else Commit("build.broken");

        var refused = await Refused("quick-landed", "dev");

        refused.Message.ShouldContain(fault == "scope" ? "src/B/late.cs" : "build");
        Git(Repo, "rev-parse", "main").ShouldBe(main);
        (await Item()).State.ShouldBe("merging");
    }

    [Fact]
    public async Task A_rebuild_files_fresh_reviews_that_must_pass_before_the_story_lands()
    {
        World();
        await ToMerging();
        await Refused("rebuild", "dev", D(("items", L(D(("type", "code-review"), ("title", "C"))))));
        await Refused("rebuild", "dev");
        await Refused("rebuild", "human", Reviews("n"));

        await Do("rebuild", "dev", Reviews("n"));

        (await Item()).State.ShouldBe("quick-ready");
        (await Item("S-1.cr")).State.ShouldBe("passed");
        (await Item("S-1.crn")).State.ShouldBe("pending");
        await Do("claim", "dev");
        await Do("submitted", "dev");
        await Refused("approved", "human");
        await PassReviews("n");
        await Do("approved", "human");
        await Do("claim", "dev");
        await Do("quick-landed", "dev");
        (await Item()).State.ShouldBe("done");
    }

    [Theory]
    [InlineData("human")]
    [InlineData("architect")]
    public async Task A_quick_fix_sent_back_from_review_returns_to_its_builder_with_fresh_reviews_and_its_work(string role)
    {
        World();
        await ToInReview();
        await Do("claim", "code-reviewer", id: "S-1.cr");
        await Do("approved", "code-reviewer", Clean(), "S-1.cr");
        var head = Git(Repo, "rev-parse", "task/S-1");

        var sent = await Do("rebuild", role, Reviews("n"));

        sent.AfterFailures.ShouldBeEmpty();
        (await Item()).State.ShouldBe("quick-ready");
        (await Item("S-1.cr")).State.ShouldBe("passed");
        (await Item("S-1.sr")).State.ShouldBe("obsolete");
        (await Item("S-1.crn")).State.ShouldBe("pending");
        (await Item("S-1.srn")).State.ShouldBe("pending");
        Directory.Exists(Worktree).ShouldBeTrue();
        Git(Repo, "rev-parse", "task/S-1").ShouldBe(head);
        await Do("claim", "dev");
        Commit("src/A/y.cs");
        await Do("submitted", "dev");
        await Refused("approved", "human");
        await PassReviews("n");
        await Do("approved", "human");
    }

    [Fact]
    public async Task Findings_open_at_a_send_back_stay_open_and_block_the_landing_until_fixed()
    {
        World();
        await ToInReview();
        await Do("claim", "code-reviewer", id: "S-1.cr");
        await Do("changes-requested", "code-reviewer", ReviewFindings(), "S-1.cr");
        await Do("claim", "security-reviewer", id: "S-1.sr");

        await Do("rebuild", "human", Reviews("n"));

        (await Item("S-1.cr")).State.ShouldBe("changes-requested");
        var sr = await Item("S-1.sr");
        sr.State.ShouldBe("obsolete");
        sr.Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBeNull();
        // The finding and the unmet criterion each filed one.
        var findings = (await _store.Find(new ItemFilter(), Ct)).Where(i => i.Fields[HierarchyFields.Type] is "finding").ToList();
        findings.Select(f => f.State).ShouldBe(["open", "open"]);
        await Do("claim", "dev");
        await Do("submitted", "dev");
        await PassReviews("n");
        await Refused("approved", "human");

        foreach (var finding in findings)
        {
            await Do("claim", "dev", id: finding.Id);
            await Do("fixed", "dev", D(), finding.Id);
        }

        (await Item("S-1.cr")).State.ShouldBe("pending");
        await Refused("approved", "human");
        await Do("claim", "code-reviewer", id: "S-1.cr");
        await Do("approved", "code-reviewer", Clean(), "S-1.cr");
        await Do("approved", "human");
    }

    [Fact]
    public async Task A_risk_waiting_on_a_human_survives_a_send_back()
    {
        World();
        await ToInReview();
        await Do("claim", "security-reviewer", id: "S-1.sr");
        await Do("risk-raised", "security-reviewer", Risk(), "S-1.sr");

        await Do("rebuild", "human", Reviews("n"));

        (await Item("S-1.sr")).State.ShouldBe("awaiting-decision");
        (await Item("S-1.sr.risk")).State.ShouldBe("open");
    }

    [Theory]
    [InlineData("human")]
    [InlineData("architect")]
    public async Task A_quick_fix_is_not_sent_back_to_planning(string role)
    {
        World();
        await ToInReview();

        await Refused("changes-requested", role);
    }

    [Theory]
    [InlineData("done")]
    [InlineData("obsolete")]
    public async Task A_full_path_story_is_sent_back_to_planning_and_never_to_a_quick_build(string task)
    {
        World();
        Story("in-review");
        Child("S-1.t", "task", task);

        await Refused("rebuild", "human", Reviews("n"));
        await Do("changes-requested", "human");

        (await Item()).State.ShouldBe("defined");
    }

    [Fact]
    public async Task Sending_a_quick_fix_back_needs_both_new_reviews_and_is_not_the_builders_move()
    {
        World();
        await ToInReview();

        await Refused("rebuild", "human");
        await Refused("rebuild", "human", D(("items", L(D(("type", "code-review"), ("title", "C"))))));
        await Refused("rebuild", "human", D(("items", L(D(("type", "security-review"), ("title", "S"))))));
        await Refused("rebuild", "dev", Reviews("n"));
    }

    [Fact]
    public void A_passed_review_has_no_way_out()
    {
        World();

        var moves = _def.Actions.Where(a => a.From == "passed" && a.On.Name == "submit" && a.Type is "code-review" or "security-review")
            .Select(a => a.On.Data?.GetValueOrDefault("trigger") as string ?? a.On.Name).Distinct();

        moves.ShouldBe(["tags-added", "tags-removed"], ignoreOrder: true);
    }

    // Current behaviour, to be closed by the review gate: with the rebuild's reviews retired the older passed ones satisfy it.
    [Fact]
    public async Task Retiring_the_rebuild_reviews_lets_the_older_passes_satisfy_the_gate()
    {
        World();
        await ToMerging();
        await Do("rebuild", "dev", Reviews("n"));
        foreach (var id in new[] { "S-1.crn", "S-1.srn" }) await Do("retired", "architect", D(("reason", "r")), id);
        await Do("claim", "dev");
        await Do("submitted", "dev");
        await Do("approved", "human");
        await Do("claim", "dev");

        await Do("quick-landed", "dev");
    }

    public static IEnumerable<TheoryDataRow<string, string, bool>> RiskRows() =>
        from path in new[] { true, false }
        from row in new (string Id, string Role)[] { ("S-1.cr", "code-reviewer"), ("S-1.sr", "security-reviewer") }
        select new TheoryDataRow<string, string, bool>(row.Id, row.Role, path);

    [Theory]
    [MemberData(nameof(RiskRows))]
    [InlineData("S-1", "spec-reviewer", true)]
    public async Task A_reviewer_hands_a_risk_to_a_human_in_the_first_round(string id, string role, bool quick)
    {
        World();
        if (id == "S-1") await ToFitReview();
        else if (quick) await ToInReview();
        else
        {
            Story("in-review");
            Child("S-1.t", "task", "done");
            Child("S-1.cr", "code-review", "pending");
            Child("S-1.sr", "security-review", "pending");
        }

        await Refused("risk-raised", role, Risk(), id);
        await Do("claim", role, id: id);
        var from = (await Item(id)).State;
        await Refused("risk-raised", role, D(("items", L())), id);
        await Refused("risk-raised", role, D(("items", L(((List<object?>)Risk()["items"]!)[0], D(("type", "decision"), ("title", "b"), ("description", "c"))))), id);
        await Refused("risk-raised", role, D(("items", L(D(("type", "decision"), ("title", " "), ("description", "r"))))), id);
        await Refused("risk-raised", role, D(("items", L(D(("type", "decision"), ("title", "t"))))), id);
        await Refused("risk-raised", role, Risk(" "), id);
        await Refused("risk-raised", role, Risk(), id, "other");

        await Do("risk-raised", role, Risk(), id);

        var parked = await Item(id);
        parked.State.ShouldBe("awaiting-decision");
        parked.Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBeNull();
        var decision = await Item(id + ".risk");
        decision.State.ShouldBe("open");
        decision.Fields["description"].ShouldBe("touches auth");
        if (id != "S-1") (await Item()).State.ShouldBe("in-review");
        await Do("answer", "human", D(("answer", "ok")), id + ".risk");
        (await Item(id)).State.ShouldBe(from);
    }

    [Fact]
    public async Task A_builder_has_no_risk_move()
    {
        World();
        await ToQuickReady();
        await Do("claim", "dev");

        await Refused("risk-raised", "dev", Risk());
    }

    [Fact]
    public async Task A_full_path_story_still_needs_a_task_to_reach_review()
    {
        World();
        Story("in-progress");

        var empty = await _engine.Fire(new Event("child-settled", "S-1", "system", D()), Ct);

        empty.IsOk.ShouldBeFalse();
        empty.Violation!.Message.ShouldContain("children-all-in");
        (await Item()).State.ShouldBe("in-progress");
        Child("T-1", "task", "done");
        (await _engine.Fire(new Event("child-settled", "S-1", "system", D()), Ct)).IsOk.ShouldBeTrue();
        (await Item()).State.ShouldBe("in-review");
    }
}
