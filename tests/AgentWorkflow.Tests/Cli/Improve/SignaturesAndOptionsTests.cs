using AgentWorkflow.Cli.Improve;
using Microsoft.Extensions.Configuration;
using Shouldly;
using static AgentWorkflow.Tests.Cli.Improve.ImproveFixtures;

namespace AgentWorkflow.Tests.Cli.Improve;

public sealed class SignaturesAndOptionsTests
{
    [Theory]
    [InlineData("A | B  | C", "a|b|c")]
    [InlineData("  Scope Question|DEV |  Rule   One ", "scope question|dev|rule one")]
    [InlineData("a|b|c", "a|b|c")]
    public void Normalise_trims_collapses_whitespace_and_lowercases_each_field(string raw, string canonical) =>
        Signatures.Normalise(raw).ShouldBe(canonical);

    [Fact]
    public void Normalise_composes_unicode_so_equivalent_spellings_match() =>
        Signatures.Normalise("é|b|c").ShouldBe(Signatures.Normalise("é|b|c"));

    [Fact]
    public void The_exact_match_pattern_matches_the_whole_text_and_treats_the_signature_literally()
    {
        var pattern = Signatures.ExactMatchPattern("a.b|c|d");

        System.Text.RegularExpressions.Regex.IsMatch("a.b|c|d", pattern).ShouldBeTrue();
        System.Text.RegularExpressions.Regex.IsMatch("axb|c|d", pattern).ShouldBeFalse();
        System.Text.RegularExpressions.Regex.IsMatch("a.b|c|d|e", pattern).ShouldBeFalse();
    }

    [Fact]
    public void Options_bind_from_the_Improve_section_including_indexed_lists()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Improve:Role"] = "improver",
            ["Improve:Actor"] = "improve-1",
            ["Improve:Detect:Types:0"] = "story",
            ["Improve:Detect:Types:1"] = "task",
            ["Improve:Detect:WindowDays"] = "30",
            ["Improve:Intake:Anchor:Item"] = "EPIC-01",
            ["Improve:Verify:Window:Days"] = "5",
            ["Improve:Thresholds:Recurrence"] = "4",
        }).Build();

        var options = config.GetSection(ImproveOptions.Section).Get<ImproveOptions>()!;

        options.Role.ShouldBe("improver");
        options.Detect.Types.ShouldBe(["story", "task"]);
        options.Detect.WindowDays.ShouldBe(30);
        options.Intake.Anchor.Item.ShouldBe("EPIC-01");
        options.Verify.Window.Days.ShouldBe(5);
        options.Verify.Window.CompletedItems.ShouldBeNull();
        options.Thresholds.Recurrence.ShouldBe(4);
        options.Thresholds.FlagsPerSignature.ShouldBe(3);
    }

    [Theory]
    [InlineData(ImproveCommandKind.Detect)]
    [InlineData(ImproveCommandKind.Intake)]
    [InlineData(ImproveCommandKind.Verify)]
    public void A_complete_setup_is_valid_for_every_command(ImproveCommandKind kind) => Options().Validate(kind).IsOk.ShouldBeTrue();

    [Fact]
    public void An_empty_setup_reports_every_problem_at_once_each_naming_its_key()
    {
        var result = new ImproveOptions().Validate(ImproveCommandKind.Intake);

        result.IsOk.ShouldBeFalse();
        var targets = result.Violations.Select(v => v.Target).ToList();
        targets.ShouldContain("Improve:Role");
        targets.ShouldContain("Improve:Actor");
        targets.ShouldContain("Improve:Intake:FlagType");
        targets.ShouldContain("Improve:Intake:Anchor:Item");
        targets.ShouldContain("Improve:Intake:ImprovementType");
        result.Violations.ShouldAllBe(v => ImproveOptions.IsConfig(v));
    }

    [Fact]
    public void Detect_needs_a_type_and_a_positive_window()
    {
        var options = Options();
        options.Detect.Types = [];
        options.Detect.WindowDays = 0;

        var targets = options.Validate(ImproveCommandKind.Detect).Violations.Select(v => v.Target).ToList();

        targets.ShouldBe(["Improve:Detect:Types", "Improve:Detect:WindowDays"]);
    }

    [Fact]
    public void A_signature_pattern_that_is_not_a_regular_expression_is_refused()
    {
        var options = Options();
        options.Intake.SignaturePattern = "([";

        options.Validate(ImproveCommandKind.Intake).Violation!.Target.ShouldBe("Improve:Intake:SignaturePattern");
    }

    [Fact]
    public void Verify_needs_a_window_and_the_completed_types_that_go_with_a_completed_item_count()
    {
        var none = Options();
        none.Verify.Window = new WindowOptions();
        var noTypes = Options();
        noTypes.Verify.CompletedTypes = [];

        none.Validate(ImproveCommandKind.Verify).Violation!.Target.ShouldBe("Improve:Verify:Window");
        noTypes.Validate(ImproveCommandKind.Verify).Violation!.Target.ShouldBe("Improve:Verify:CompletedTypes");
    }

    [Fact]
    public void Intake_needs_the_children_property_the_metric_and_the_title_part_because_none_has_a_safe_default()
    {
        var options = Options();
        options.Intake.Anchor.ChildrenProperty = "";
        options.Intake.BaselineMetric = "";
        options.Intake.Parts.Title = "";

        var targets = options.Validate(ImproveCommandKind.Intake).Violations.Select(v => v.Target).ToList();

        targets.ShouldBe(["Improve:Intake:Anchor:ChildrenProperty", "Improve:Intake:BaselineMetric", "Improve:Intake:Parts:Title"]);
    }

    [Fact]
    public void Verify_needs_the_baseline_metric()
    {
        var options = Options();
        options.Intake.BaselineMetric = "";

        options.Validate(ImproveCommandKind.Verify).Violation!.Target.ShouldBe("Improve:Intake:BaselineMetric");
    }

    private static List<string?> Unknown(Dictionary<string, string?> settings) =>
        [.. ImproveOptions.UnknownKeys(new ConfigurationBuilder().AddInMemoryCollection(settings).Build().GetSection(ImproveOptions.Section)).Select(v => v.Target)];

    [Fact]
    public void Every_known_key_including_indexed_lists_is_accepted()
    {
        Unknown(new()
        {
            ["Improve:Role"] = "r",
            ["improve:intake:flagtype"] = "flag",
            ["Improve:Intake:Anchor:ChildrenProperty"] = "items",
            ["Improve:Intake:AbsorbStates:0"] = "backlog",
            ["Improve:Verify:Window:Days"] = "3",
        }).ShouldBeEmpty();
    }

    [Fact]
    public void A_key_no_option_reads_is_refused_with_its_path()
    {
        Unknown(new()
        {
            ["Improve:Rol"] = "r",
            ["Improve:Intake:Anchor:Itm"] = "x",
            ["Improve:Detect:Types:first"] = "story",
            ["Improve:Thresholds:Recurrence:Deep"] = "1",
        }).Order().ShouldBe(["Improve:Detect:Types:first", "Improve:Intake:Anchor:Itm", "Improve:Rol", "Improve:Thresholds:Recurrence:Deep"]);
    }
}
