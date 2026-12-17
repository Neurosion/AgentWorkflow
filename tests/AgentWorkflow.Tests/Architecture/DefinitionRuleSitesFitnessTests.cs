using System.Text.Json;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// TC-c5: a definition rule added in a newer package goes through DefinitionRules (rule id, added-in version, fix in the message). A raw
// raise site (`YamlLoadException.At(`, `new Violation(`, `.Fail(`) in the definition loader and command code is counted per file against a
// checked-in baseline, so a new one fails here and its author reads the message below.
public sealed class DefinitionRuleSitesFitnessTests
{
    private const string BaselineFile = "tests/AgentWorkflow.Tests/Architecture/definition-rule-sites.json";
    private static readonly string[] Markers = ["YamlLoadException.At(", "new Violation(", ".Fail("];

    private static readonly string[] Roots = ["Definitions", "Commands"];
    private static readonly string[] Singles = [Path.Combine("Contracts", "YamlTree.cs"), Path.Combine("Contracts", "PartDisplay.cs")];

    internal static IReadOnlyDictionary<string, int[]> Count(IEnumerable<(string Path, string Text)> files) =>
        files.ToDictionary(f => f.Path, f => Markers.Select(m => Occurrences(f.Text, m)).ToArray(), StringComparer.Ordinal);

    private static int Occurrences(string text, string marker)
    {
        var count = 0;
        for (var at = text.IndexOf(marker, StringComparison.Ordinal); at >= 0; at = text.IndexOf(marker, at + marker.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    internal static IReadOnlyList<string> Drift(IReadOnlyDictionary<string, int[]> baseline, IReadOnlyDictionary<string, int[]> actual)
    {
        var drift = new List<string>();
        foreach (var path in baseline.Keys.Union(actual.Keys).Order(StringComparer.Ordinal))
        {
            var want = baseline.GetValueOrDefault(path, new int[Markers.Length]);
            var have = actual.GetValueOrDefault(path, new int[Markers.Length]);
            if (!want.SequenceEqual(have))
                drift.Add($"{path}: baseline [{string.Join(", ", want)}], found [{string.Join(", ", have)}] for [{string.Join(", ", Markers)}]");
        }
        return drift;
    }

    internal static string Advice(IReadOnlyList<string> drift) =>
        "Raise sites changed:\n" + string.Join("\n", drift) +
        "\nA definition rule goes through DefinitionRules.Refuse or DefinitionRules.Violation (rule id, added-in version, fix) and an IDefinitionRule, not a raw site." +
        " Raise the baseline only for a runtime refusal or parse error, never for a definition rule.";

    private static IEnumerable<(string Path, string Text)> SourceFiles()
    {
        var core = SourceTree.ProjectDir("AgentWorkflow.Core");
        var files = Roots.SelectMany(r => SourceTree.CSharpFiles("AgentWorkflow.Core").Where(f => Path.GetRelativePath(core, f).StartsWith(r + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            .Concat(Singles.Select(s => Path.Combine(core, s)));
        return files.Select(f => (Path.GetRelativePath(core, f).Replace('\\', '/'), File.ReadAllText(f)));
    }

    [Fact]
    public void Raise_sites_match_the_baseline()
    {
        var json = File.ReadAllText(Path.Combine(SourceTree.Root, BaselineFile));
        var baseline = JsonSerializer.Deserialize<Dictionary<string, int[]>>(json)!;

        var drift = Drift(baseline, Count(SourceFiles()));

        drift.ShouldBeEmpty(Advice(drift));
    }

    [Fact]
    public void A_fixture_with_one_extra_site_fails_with_the_advice()
    {
        var baseline = new Dictionary<string, int[]> { ["Definitions/X.cs"] = [1, 0, 0] };
        var actual = Count([("Definitions/X.cs", "throw YamlLoadException.At(\"a\", p, m); throw YamlLoadException.At(\"b\", p, m);")]);

        var drift = Drift(baseline, actual);

        drift.ShouldHaveSingleItem().ShouldContain("Definitions/X.cs");
        Advice(drift).ShouldContain("only for a runtime refusal or parse error, never for a definition rule");
    }
}
