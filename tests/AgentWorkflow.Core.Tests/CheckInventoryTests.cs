using System.Text.RegularExpressions;
using AgentWorkflow.Core.Definitions;
using Shouldly;

namespace AgentWorkflow.Core.Tests;

// docs/workflow-reference.md "Checks" lists every server check with its class. The loader's two maps are the source; the shipped samples show
// what the loader really injects; the invariant rows are the ruled list.
public sealed partial class CheckInventoryTests
{
    private const string Guard = "guard";
    private const string KeyDriven = "key-driven";
    private const string Invariant = "invariant";

    // The ruled invariants (decision AGENTWF-US-112.invariants): no YAML key switches them off. Relation cycles (`cycles:`) and the
    // cascade limit (`cascade.max-steps`) have keys, so they are key-driven rows.
    private static readonly string[] RuledInvariants =
    [
        "role gate", "child type rule", "parent cycle", "reconcile block", "lost race",
        "store write validators", "identity verification", "token-checked writes", "command allowlist",
    ];

    // Conditions that are a link constraint or an engine limit, not a command call a compiled action shows.
    private static readonly string[] NotCommands = ["acyclic", "cascade-limit"];

    // Each loader key and the shipped sample that uses it. The sample must carry the key's text and compile to every condition the map lists for it.
    private static readonly (string Key, string File, string Marker)[] Fixtures =
    [
        ("lease-claimed-by", "features/01-minimal.workflow.yaml", "lease-claimed-by: true"),
        ("lease-free", "agentworkflow.workflow.yaml", "lease-free: true"),
        ("sections-present", "features/06-guards-and-output.workflow.yaml", "sections-present:"),
        ("fields-present", "features/06-guards-and-output.workflow.yaml", "fields-present:"),
        ("no-unresolved", "features/06-guards-and-output.workflow.yaml", "no-unresolved:"),
        ("parent-in", "features/10-children-and-rollups.workflow.yaml", "parent-in:"),
        ("children", "features/10-children-and-rollups.workflow.yaml", "children: {type"),
        ("iterations", "features/14-bounce-cap.workflow.yaml", "iterations: {"),
        ("scope-within", "features/19-path-sets.workflow.yaml", "scope-within:"),
        ("scope-outside", "features/19-path-sets.workflow.yaml", "scope-outside:"),
        ("holds", "agentworkflow.workflow.yaml", "holds: {"),
        ("output.schema", "features/06-guards-and-output.workflow.yaml", "schema:"),
        ("output.ids", "features/15-effects.workflow.yaml", "ids: stale"),
        ("output.review", "features/17-review-and-findings.workflow.yaml", "review: {covers"),
        ("output.link-targets", "features/16-side-actions.workflow.yaml", "link-targets: {"),
        ("output.resolves", "features/17-review-and-findings.workflow.yaml", "resolves:"),
        ("when", "features/06-guards-and-output.workflow.yaml", "when: {"),
        ("lease", "features/03-leases.workflow.yaml", "lease: PT4H"),
        ("on: lease-expired", "features/03-leases.workflow.yaml", "on: lease-expired"),
        ("links.cycles", "features/06-guards-and-output.workflow.yaml", "cycles: false"),
        ("cascade.max-steps", "features/10-children-and-rollups.workflow.yaml", "max-steps:"),
    ];

    private static string Root()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "docs", "workflow-reference.md"))) return d.FullName;
        throw new DirectoryNotFoundException("docs/workflow-reference.md not found above the test binary");
    }

    private static string ChecksSection(string markdown)
    {
        var text = markdown.Replace("\r\n", "\n", StringComparison.Ordinal);
        var start = text.IndexOf("\n## Checks\n", StringComparison.Ordinal);
        start.ShouldBeGreaterThan(-1, "docs/workflow-reference.md has no '## Checks' section");
        var end = text.IndexOf("\n## ", start + 1, StringComparison.Ordinal);
        return end < 0 ? text[start..] : text[start..end];
    }

    internal static IReadOnlyList<(string Class, string Name, string Code)> Rows(string section) =>
    [
        .. section.Split('\n')
            .Select(l => RowPattern().Match(l))
            .Where(m => m.Success)
            .Select(m => (m.Groups["class"].Value, m.Groups["name"].Value, m.Groups["code"].Value))
    ];

    [GeneratedRegex(@"^\| `(?<name>[^`]+)` \| (?<class>guard|key-driven|invariant) \| [^|]+ \| (?<code>\S[^|]*) \|$")]
    private static partial Regex RowPattern();

    // The doc rows a definition of the checks must have: (class, name).
    internal static IReadOnlyList<(string Class, string Name)> Expected() =>
    [
        .. ProductYamlLoader.GuardConditions.Keys.Select(k => (Guard, k)),
        .. ProductYamlLoader.InjectedConditions.Values.SelectMany(v => v).Distinct(StringComparer.Ordinal).Select(n => (KeyDriven, n)),
        .. RuledInvariants.Select(n => (Invariant, n)),
    ];

    /// <summary>What is wrong between the expected checks and the section's rows; empty when they match.</summary>
    internal static IReadOnlyList<string> Problems(IReadOnlyList<(string Class, string Name)> expected, string section)
    {
        var rows = Rows(section);
        var problems = new List<string>();
        foreach (var (cls, name) in expected.Where(e => !rows.Any(r => (r.Class, r.Name) == e)))
            problems.Add($"missing row: {cls} '{name}'");
        foreach (var (cls, name, _) in rows.Where(r => !expected.Contains((r.Class, r.Name))))
            problems.Add($"stale row: {cls} '{name}'");
        foreach (var dup in rows.GroupBy(r => (r.Class, r.Name)).Where(g => g.Count() > 1))
            problems.Add($"duplicate row: {dup.Key.Class} '{dup.Key.Name}'");
        return problems;
    }

    // The condition names the shipped samples really compile to, in `if` (with the link guard apart) and in `do`.
    private static (SortedSet<string> If, SortedSet<string> Do) Observed()
    {
        var ifs = new SortedSet<string>(StringComparer.Ordinal);
        var dos = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var name in ProductSamplesTests.Names())
        {
            var definition = ProductSamplesTests.Load(name).Value!;
            foreach (var action in definition.Actions)
            {
                foreach (var call in (action.If ?? []).Where(c => c.Link is null)) ifs.Add(call.Name);
                foreach (var call in action.Do ?? []) dos.Add(call.Name);
            }
        }

        return (ifs, dos);
    }

    // TC-I1: no condition a sample compiles to is missing from the maps.
    [Fact]
    public void Every_condition_a_sample_compiles_to_is_in_a_loader_map()
    {
        var (ifs, _) = Observed();
        var listed = ProductYamlLoader.GuardConditions.Values.Concat(ProductYamlLoader.InjectedConditions.Values).SelectMany(v => v).ToHashSet(StringComparer.Ordinal);

        ifs.Where(n => !listed.Contains(n)).ShouldBeEmpty("a condition the loader injects is not in GuardConditions or InjectedConditions");
    }

    // TC-I1: no map entry names a condition the loader never produces.
    [Fact]
    public void Every_listed_condition_is_produced_by_some_sample()
    {
        var (ifs, dos) = Observed();
        var seen = ifs.Concat(dos).ToHashSet(StringComparer.Ordinal);
        var listed = ProductYamlLoader.GuardConditions.Values.Concat(ProductYamlLoader.InjectedConditions.Values).SelectMany(v => v);

        listed.Where(n => !NotCommands.Contains(n) && !seen.Contains(n)).ShouldBeEmpty("a mapped condition appears in no sample: stale or untested entry");
    }

    // Each key a map lists has a pinned sample.
    [Fact]
    public void Every_loader_key_has_a_fixture_and_no_fixture_is_unused()
    {
        var keys = ProductYamlLoader.GuardConditions.Keys.Concat(ProductYamlLoader.InjectedConditions.Keys).OrderBy(k => k, StringComparer.Ordinal);

        Fixtures.Select(f => f.Key).OrderBy(k => k, StringComparer.Ordinal).ShouldBe(keys);
    }

    // The key's sample really uses the key and the loader compiles it to the listed conditions.
    [Theory]
    [MemberData(nameof(FixtureKeys))]
    public void A_sample_that_uses_a_key_compiles_to_its_conditions(string key)
    {
        var (_, file, marker) = Fixtures.Single(f => f.Key == key);
        var samples = Path.Combine(Root(), "samples");
        File.ReadAllText(Path.Combine(samples, file)).ShouldContain(marker, customMessage: $"{file} no longer uses '{key}'");
        var names = ProductYamlLoader.GuardConditions.TryGetValue(key, out var guard) ? guard : ProductYamlLoader.InjectedConditions[key];

        var definition = ProductSamplesTests.Load(file).Value!;
        var compiled = definition.Actions.SelectMany(a => (a.If ?? []).Concat(a.Do ?? [])).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);

        var commands = names.Where(n => !NotCommands.Contains(n)).ToList();
        // `resolves` lowers to resolve-cited when any entry cites, else to resolve-activities: one sample shows one of the two.
        var shown = key == "output.resolves" ? commands.Any(compiled.Contains) : commands.All(compiled.Contains);
        shown.ShouldBeTrue($"{file} with '{key}' does not compile to the listed conditions");
    }

    public static TheoryData<string> FixtureKeys => [.. Fixtures.Select(f => f.Key)];

    // TC-I2: the shipped doc matches the maps.
    [Fact]
    public void The_checks_section_lists_every_check_with_its_class_and_no_other()
    {
        var section = ChecksSection(File.ReadAllText(Path.Combine(Root(), "docs", "workflow-reference.md")));

        var problems = Problems(Expected(), section);

        problems.ShouldBeEmpty(string.Join('\n', problems));
    }

    [Fact]
    public void The_plugin_copy_carries_the_same_checks_section()
    {
        var shipped = ChecksSection(File.ReadAllText(Path.Combine(Root(), "docs", "workflow-reference.md")));
        var copy = ChecksSection(File.ReadAllText(Path.Combine(Root(), "samples", "claude-code", "plugin", "docs", "workflow-reference.md")));

        copy.ShouldBe(shipped);
    }

    // TC-I3: a check the doc lacks is named.
    [Fact]
    public void A_condition_missing_from_the_doc_is_named()
    {
        var section = ChecksSection(File.ReadAllText(Path.Combine(Root(), "docs", "workflow-reference.md")));
        var expected = Expected().Append((KeyDriven, "brand-new-condition")).ToList();

        Problems(expected, section).ShouldContain("missing row: key-driven 'brand-new-condition'");
    }

    // TC-I3: a row the checks do not back is named.
    [Fact]
    public void A_doc_row_with_no_check_is_named()
    {
        var section = ChecksSection(File.ReadAllText(Path.Combine(Root(), "docs", "workflow-reference.md")));
        var without = Expected().Where(e => e != (KeyDriven, "compare")).ToList();

        Problems(without, section).ShouldContain("stale row: key-driven 'compare'");
    }

    [Fact]
    public void A_row_without_a_code_is_named()
    {
        const string section = "\n## Checks\n\n| Check | Class | Switched by | Code |\n|---|---|---|---|\n| `compare` | key-driven | `when` |   |\n";

        Rows(section).ShouldBeEmpty();
        Problems([(KeyDriven, "compare")], section).ShouldContain("missing row: key-driven 'compare'");
    }

    // TC-I4: the invariant rows are exactly the ruled list.
    [Fact]
    public void The_invariant_rows_equal_the_ruled_list()
    {
        var section = ChecksSection(File.ReadAllText(Path.Combine(Root(), "docs", "workflow-reference.md")));

        Rows(section).Where(r => r.Class == Invariant).Select(r => r.Name).ShouldBe(RuledInvariants, ignoreOrder: true);
    }

    // No YAML key a loader map names is an invariant: invariants have no switch.
    [Fact]
    public void No_invariant_is_a_loader_key()
    {
        var keys = ProductYamlLoader.GuardConditions.Keys.Concat(ProductYamlLoader.InjectedConditions.Keys);

        keys.Intersect(RuledInvariants).ShouldBeEmpty();
    }
}
