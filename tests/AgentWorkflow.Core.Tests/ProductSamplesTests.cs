using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Runs every shipped sample (samples/*.workflow.yaml and samples/features/*.workflow.yaml) through ProductYamlLoader.LoadCombined.
// A sample either loads, or is listed in Gaps with the violation code and message fragment of its first blocker.
// A listed gap is asserted exactly, so the test fails when the gap is closed and the entry must be removed.
public sealed class ProductSamplesTests
{
    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    // File (relative to samples/) -> first blocker the loader reports (code, message fragment). A listed gap is asserted exactly.
    private static readonly Dictionary<string, (string Code, string Fragment)> Gaps = new(StringComparer.Ordinal)
    {
    };

    private static string Root()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "samples", "features"))) return d.FullName;
        throw new DirectoryNotFoundException("samples/features not found above the test binary");
    }

    private static string Features() => Path.Combine(Root(), "samples", "features");

    private static string Samples_() => Path.Combine(Root(), "samples");

    public static IEnumerable<string> Names() =>
        Directory.GetFiles(Samples_(), "*.workflow.yaml").Concat(Directory.GetFiles(Features(), "*.workflow.yaml"))
            .Select(f => Path.GetRelativePath(Samples_(), f).Replace('\\', '/')).OrderBy(n => n, StringComparer.Ordinal);

    public static IEnumerable<TheoryDataRow<string>> Samples() => Names().Select(n => new TheoryDataRow<string>(n));

    // Loads samples/<name> against samples/commands.yaml, as the server does.
    internal static Outcome<CombinedDefinition> Load(string name)
    {
        var clock = new FixedClock();
        var catalog = SampleRepo.Catalog();
        var loader = new ProductYamlLoader(
            [catalog, new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
             new LeaseCommands(clock), new ActivityCriteriaCommands(clock), new LinkCommands(), new ScopeCommands(),
             new HierarchyCommands(), new GateCommands()],
            schemaRoot: Path.GetDirectoryName(Path.Combine(Samples_(), name)));
        return loader.LoadCombined(File.ReadAllText(Path.Combine(Samples_(), name)));
    }

    public static IEnumerable<TheoryDataRow<string>> RepoWorkflows() =>
        [new("agentworkflow.workflow.yaml"), new("agentworkflow.dogfood.workflow.yaml")];

    private static string Trigger(ActionDefinition a) => a.On.Data is { } d && d.TryGetValue("trigger", out var t) ? t?.ToString() ?? "" : a.On.Name;

    private static string StepText(CommandCall c) => c.Name + (c.Inputs is null ? "" : "(" + string.Join(",", c.Inputs.Select(i => $"{i.Key}={i.Value}")) + ")") + "->" + (c.Fire ?? "-");

    [Theory]
    [MemberData(nameof(RepoWorkflows))]
    public void Cleanup_steps_fire_cleanup_skipped_only_at_landing_and_obsolete_moves_and_review_transitions_keep_unfired_only(string name)
    {
        var def = Load(name).Value!;

        var withCleanup = def.Actions
            .Where(a => a.After?.Any(c => c.Name is "clean-task-worktrees" or "clean-obsolete-worktrees" or "remove-review-checkouts") == true)
            .GroupBy(a => $"{a.Type}:{Trigger(a)}")
            .ToDictionary(g => g.Key, g => g.First().After!.Where(c => c.Name.StartsWith("clean-") || c.Name == "remove-review-checkouts").Select(StepText).ToList());

        var firing = withCleanup.Where(p => p.Value.Any(s => !s.EndsWith("->-"))).ToDictionary(p => p.Key, p => p.Value);
        firing.Keys.Order().ShouldBe(
        [
            "story:landed", "story:quick-landed", "story:obsoleted", "task:obsoleted", "task:retired", "story:effect-fire", "task:effect-fire",
        ], ignoreOrder: true);
        firing["story:landed"].ShouldBe(["clean-task-worktrees->cleanup-skipped", "remove-review-checkouts(report=flags)->cleanup-skipped"]);
        firing["story:quick-landed"].ShouldBe(["remove-review-checkouts(report=flags)->cleanup-skipped"]);
        foreach (var key in new[] { "story:obsoleted", "task:obsoleted", "task:retired", "story:effect-fire", "task:effect-fire" })
            firing[key].ShouldBe(["clean-obsolete-worktrees->cleanup-skipped", "remove-review-checkouts(report=flags)->cleanup-skipped"]);
        withCleanup.Except(firing).SelectMany(p => p.Value).ShouldAllBe(s => s == "remove-review-checkouts->-", "review transitions keep unfired only");
    }

    [Theory]
    [MemberData(nameof(RepoWorkflows))]
    public void The_cleanup_skipped_action_is_a_system_action_in_story_done_and_obsolete_and_task_obsolete_with_no_after(string name)
    {
        var def = Load(name).Value!;

        var routes = def.Actions.Where(a => Trigger(a) == "cleanup-skipped").ToList();

        routes.Select(a => $"{a.Type}:{a.From}").Distinct().ShouldBe(["story:done", "story:obsolete", "task:obsolete"], ignoreOrder: true);
        routes.ShouldAllBe(a => a.Roles.SequenceEqual(new[] { "system" }));
        routes.ShouldAllBe(a => a.After == null || a.After.Count == 0, "a fired submit starts no further command");
    }

    [Fact]
    public async Task The_catalog_passes_the_cleanup_flags_and_refuses_a_bad_report_value()
    {
        var stubs = Path.Combine(AppContext.BaseDirectory, "aw-args-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stubs);
        try
        {
            var echo = Path.Combine(stubs, "echo.ps1").Replace('\\', '/');
            File.WriteAllText(echo, "Write-Output ($args -join ' ')");
            var catalog = SampleRepo.Catalog(text => text
                .Replace("\"{repo}/scripts/clean-merged-worktrees.ps1\"", $"\"{echo}\"").Replace("\"{repo}/scripts/remove-review-checkouts.ps1\"", $"\"{echo}\""));
            Task<Outcome<CommandResult>> Run(string command, string id, params (string, object?)[] inputs) =>
                catalog.Specs().Single(s => s.Name == command).Run(
                    new CommandContext(new ItemSnapshot(id, "done", new Dictionary<string, object?>(), 0), "dev", inputs.ToDictionary(i => i.Item1, i => i.Item2), new NullBuffer()), Ct);
            static string Out(Outcome<CommandResult> r) => r.IsOk ? r.Value!.Value!.ToString()!.Trim() : r.Violation!.Message;

            Out(await Run("clean-task-worktrees", "S-1")).ShouldBe("-Id S-1 -EmitFlags -Apply");
            Out(await Run("clean-obsolete-worktrees", "S-1.a")).ShouldBe("-Id S-1.a -KeepUnmergedBranch -EmitFlags -Apply");
            System.Text.RegularExpressions.Regex.Replace(Out(await Run("remove-review-checkouts", "S-1", ("report", "flags"))), "-Repo .+? -Id", "-Repo R -Id").ShouldBe("-Repo R -Id S-1 -EmitFlags");
            System.Text.RegularExpressions.Regex.Replace(Out(await Run("remove-review-checkouts", "S-1")), "-Repo .+? -Id", "-Repo R -Id").ShouldBe("-Repo R -Id S-1");
            (await Run("remove-review-checkouts", "S-1", ("report", "bad"))).IsOk.ShouldBeFalse();
            (await Run("remove-review-checkouts", "S-1", ("report", "flags; x"))).IsOk.ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(stubs, recursive: true);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class NullBuffer : IWriteBuffer
    {
        public void Add(WriteOp op)
        {
        }
    }

    [Fact]
    public void Every_gap_names_a_sample()
    {
        Names().ShouldNotBeEmpty();
        Gaps.Keys.ShouldAllBe(k => Names().Contains(k));
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Sample_loads_or_has_its_listed_gap(string name)
    {
        var result = Load(name);
        if (Gaps.TryGetValue(name, out var gap))
        {
            result.IsOk.ShouldBeFalse($"{name} now loads: remove it from Gaps");
            result.Violation!.Code.ShouldBe(gap.Code);
            result.Violation.Message.ShouldContain(gap.Fragment);
        }
        else
        {
            result.IsOk.ShouldBeTrue($"{name}: {result.Violation?.Code} {result.Violation?.Message}");
            result.Value!.Actions.ShouldNotBeEmpty();
            result.Value.Initials.ShouldNotBeEmpty();
        }
    }
}
