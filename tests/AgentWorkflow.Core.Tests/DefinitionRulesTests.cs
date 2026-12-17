using AgentWorkflow.Core.Definitions;
using Shouldly;

namespace AgentWorkflow.Core.Tests;

// A rule added in a newer package fails the load naming the rule, the version that added it, the path and the fix.
public sealed class DefinitionRulesTests
{
    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class FakeRule(string[] paths) : IDefinitionRule
    {
        public DefinitionRules.AddedRule Rule { get; } = new("r-x", "rule-x", new PackageVersion(0, 3, 0, "0.3.0"), "set x");

        public IEnumerable<(string Path, string Detail)> Check(CombinedDefinition definition) => paths.Select(p => (p, "x is missing"));
    }

    private const string Doc = """
        roles: [dev]
        types:
          task:
            initial: todo
            states:
              todo:
                actions:
                  go: {roles: dev, to: done}
              done: {}
        """;

    private const string RenamedDoc = """
        roles: [dev]
        types:
          task:
            initial: todo
            states:
              todo:
                old-k:
                  go: {roles: dev, to: done}
              done: {}
        """;

    private static Outcome<CombinedDefinition> Load(string yaml, string running, IReadOnlyList<IDefinitionRule> rules, params HistoryEntry[] entries)
    {
        var options = new DefinitionLoadOptions(PackageVersion.Parse(running).Value!, new DefinitionHistory(entries), rules);
        var loader = new ProductYamlLoader([new LogCommands(), new LeaseCommands(new FakeClock())], load: options);
        return loader.LoadCombined(yaml);
    }

    [Fact]
    public void A_rule_that_finds_a_break_fails_the_load_naming_rule_version_path_and_fix()
    {
        var actual = Load(Doc, "0.2.0", [new FakeRule(["types.task"])]);

        actual.IsOk.ShouldBeFalse();
        actual.Violation!.Code.ShouldBe("rule-x");
        actual.Violation.Message.ShouldContain("r-x");
        actual.Violation.Message.ShouldContain("0.3.0");
        actual.Violation.Message.ShouldContain("types.task");
        actual.Violation.Message.ShouldContain("set x");
    }

    [Fact]
    public void A_rule_that_finds_nothing_and_the_shipped_rules_let_the_load_succeed()
    {
        Load(Doc, "0.2.0", [new FakeRule([])]).IsOk.ShouldBeTrue();
        DefinitionRules.Shipped.ShouldBeEmpty();
        Load(Doc, "0.2.0", DefinitionRules.Shipped).IsOk.ShouldBeTrue();
        new ProductYamlLoader([new LogCommands()]).LoadCombined(Doc).IsOk.ShouldBeTrue();
    }

    [Fact]
    public void An_honoured_rename_does_not_mask_a_broken_rule()
    {
        var rename = new HistoryEntry.RenamedKey(HistoryContext.State, new Rename("old-k", "actions", new PackageVersion(0, 1, 3, "0.1.3")));

        var actual = Load(RenamedDoc, "0.1.5", [new FakeRule(["types.task"])], rename);

        actual.IsOk.ShouldBeFalse();
        actual.Violation!.Code.ShouldBe("rule-x");
    }

    [Fact]
    public void Refuse_raises_a_load_exception_with_the_rule_code_and_text()
    {
        var rule = new FakeRule([]).Rule;

        var refusal = DefinitionRules.Refuse(rule, "types.task", "x is missing");

        refusal.Message.ShouldContain("types.task");
        refusal.Message.ShouldContain("r-x");
        refusal.Message.ShouldContain("0.3.0");
        refusal.Message.ShouldContain("set x");
    }
}
