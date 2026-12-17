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
