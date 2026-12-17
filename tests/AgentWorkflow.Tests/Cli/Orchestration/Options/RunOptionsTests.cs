using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Cli.Orchestration.Options;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Orchestration.Options;

public class RunOptionsTests
{
    private static RunOptions Valid() => new()
    {
        MaxConcurrent = 2,
        Agents = new Dictionary<string, AgentOptions>
        {
            ["a"] = new() { Kind = "cli", Command = "tool" },
            ["b"] = new() { Kind = "acp", Command = "other" },
        },
        Roles = new Dictionary<string, RoleOptions>
        {
            ["r1"] = new() { Agent = "a", MaxConcurrent = 1 },
            ["r2"] = new() { Agent = "b" },
        },
    };

    private static IReadOnlyList<Violation> Failures(Outcome<RunOptions> outcome) =>
        outcome.ShouldBeOfType<Outcome<RunOptions>.Failed>().Violations;

    [Fact]
    public void Valid_options_validate()
    {
        var options = Valid();

        options.Validate().ShouldBeOfType<Outcome<RunOptions>.Ok>().Value.ShouldBeSameAs(options);
    }

    [Fact]
    public void Defaults_do_not_resume_counters_and_escalate_with_ask()
    {
        var options = new RunOptions();

        options.ResumeCounters.ShouldBeFalse();
        options.Escalation.Trigger.ShouldBe("ask");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Non_positive_global_cap_is_rejected_with_message(int cap)
    {
        var options = Valid();
        options.MaxConcurrent = cap;

        var failures = Failures(options.Validate());

        failures.Count.ShouldBe(1);
        failures[0].Target.ShouldBe("Run:MaxConcurrent");
        failures[0].Message.ShouldContain("greater than 0");
    }

    [Fact]
    public void Non_positive_role_cap_is_rejected()
    {
        var options = Valid();
        options.Roles["r1"].MaxConcurrent = 0;

        Failures(options.Validate()).Select(v => v.Target).ShouldBe(["Run:Roles:r1:MaxConcurrent"]);
    }

    [Fact]
    public void Role_naming_unknown_agent_is_rejected()
    {
        var options = Valid();
        options.Roles["r2"].Agent = "missing";

        var failures = Failures(options.Validate());

        failures.Select(v => v.Target).ShouldBe(["Run:Roles:r2:Agent"]);
        failures[0].Message.ShouldContain("missing");
    }

    [Fact]
    public void Negative_retry_max_is_rejected_but_zero_is_valid()
    {
        var zero = Valid();
        zero.Retry.Max = 0;
        zero.Validate().ShouldBeOfType<Outcome<RunOptions>.Ok>();

        var negative = Valid();
        negative.Retry.Max = -1;
        Failures(negative.Validate()).Select(v => v.Target).ShouldBe(["Run:Retry:Max"]);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(1.0)]
    [InlineData(-0.5)]
    public void Heartbeat_fraction_must_be_between_zero_and_one(double fraction)
    {
        var options = Valid();
        options.Heartbeat.Fraction = fraction;

        Failures(options.Validate()).Select(v => v.Target).ShouldBe(["Run:Heartbeat:Fraction"]);
    }

    [Fact]
    public void Non_positive_limits_are_rejected_globally_and_per_role()
    {
        var options = Valid();
        options.Limits = new() { WallClock = TimeSpan.Zero, MaxTurns = 0, MaxTokens = -5 };
        options.Roles["r1"].Limits = new() { MaxTurns = -1 };

        Failures(options.Validate()).Select(v => v.Target).ShouldBe(
        [
            "Run:Limits:WallClock", "Run:Limits:MaxTurns", "Run:Limits:MaxTokens", "Run:Roles:r1:Limits:MaxTurns",
        ]);
    }

    [Fact]
    public void Every_problem_is_reported_at_once()
    {
        var options = Valid();
        options.MaxConcurrent = 0;
        options.Retry.Max = -1;
        options.Roles["r2"].Agent = "missing";

        Failures(options.Validate()).Count.ShouldBe(3);
    }

    [Fact]
    public void Agent_without_command_is_rejected()
    {
        var options = Valid();
        options.Agents["a"].Command = "";

        Failures(options.Validate()).Select(v => v.Target).ShouldBe(["Run:Agents:a:Command"]);
    }

    [Fact]
    public void AgentFor_returns_the_mapped_agent_with_its_name()
    {
        var found = Valid().AgentFor("r2").ShouldBeOfType<Outcome<ResolvedAgent>.Ok>().Value;

        found.Name.ShouldBe("b");
        found.Agent.Kind.ShouldBe("acp");
    }

    [Fact]
    public void AgentFor_unmapped_role_fails_naming_the_role()
    {
        var failure = ((Outcome<ResolvedAgent>.Failed)Valid().AgentFor("ghost")).Violations.ShouldHaveSingleItem();

        failure.Code.ShouldBe(ViolationCode.NotFound);
        failure.Target.ShouldBe("ghost");
        failure.Message.ShouldContain("ghost");
    }

    [Fact]
    public void AgentFor_follows_a_changed_mapping()
    {
        var options = Valid();
        options.Roles["r1"].Agent = "b";

        options.AgentFor("r1").ShouldBeOfType<Outcome<ResolvedAgent>.Ok>().Value.Name.ShouldBe("b");
    }

    [Fact]
    public void LimitsFor_overlays_role_limits_on_global_limits()
    {
        var options = Valid();
        options.Limits = new() { WallClock = TimeSpan.FromMinutes(30), MaxTurns = 50, MaxTokens = 1000 };
        options.Roles["r1"].Limits = new() { MaxTurns = 5 };

        var limits = options.LimitsFor("r1");

        limits.WallClock.ShouldBe(TimeSpan.FromMinutes(30));
        limits.MaxTurns.ShouldBe(5);
        limits.MaxTokens.ShouldBe(1000);
        options.LimitsFor("r2").MaxTurns.ShouldBe(50);
        options.LimitsFor("unmapped").MaxTurns.ShouldBe(50);
    }

    [Fact]
    public void TemplateFor_prefers_role_then_global_then_null()
    {
        var options = Valid();
        options.Roles["r1"].Prompt = new() { Template = "ROLE" };

        options.TemplateFor("r1").ShouldBe("ROLE");
        options.TemplateFor("r2").ShouldBeNull();
        options.Prompt.Template = "GLOBAL";
        options.TemplateFor("r1").ShouldBe("ROLE");
        options.TemplateFor("r2").ShouldBe("GLOBAL");
        options.TemplateFor("unmapped").ShouldBe("GLOBAL");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TemplateFor_treats_blank_at_either_level_as_fall_through(string? blank)
    {
        var options = Valid();
        options.Roles["r1"].Prompt = new() { Template = blank };
        options.Prompt.Template = "GLOBAL";
        options.TemplateFor("r1").ShouldBe("GLOBAL");

        options.Prompt.Template = blank;
        options.TemplateFor("r1").ShouldBeNull();
    }

    [Fact]
    public void TemplateFor_matches_role_key_exactly()
    {
        var options = Valid();
        options.Roles["r1"].Prompt = new() { Template = "ROLE" };

        options.TemplateFor("R1").ShouldBeNull();
    }

    [Fact]
    public void TemplateFor_role_with_null_Prompt_falls_through()
    {
        var options = Valid();
        options.Prompt.Template = "GLOBAL";

        options.Roles["r1"].Prompt.ShouldBeNull();
        options.TemplateFor("r1").ShouldBe("GLOBAL");
    }

    [Fact]
    public void Role_prompt_template_without_agent_is_refused_naming_the_agent_key()
    {
        var options = Valid();
        options.Roles["r3"] = new() { Prompt = new() { Template = "T" } };

        Failures(options.Validate()).Select(v => v.Target).ShouldBe(["Run:Roles:r3:Agent"]);
    }

    [Fact]
    public void Filter_and_caps_default_to_unset_and_validate()
    {
        var options = Valid();

        options.Filter.Items.ShouldBeEmpty();
        options.Filter.Types.ShouldBeEmpty();
        options.Filter.PriorityAtMost.ShouldBeNull();
        options.MaxLaunches.ShouldBeNull();
        options.MaxTotalTokens.ShouldBeNull();
        options.Validate().ShouldBeOfType<Outcome<RunOptions>.Ok>();
    }

    [Fact]
    public void Non_positive_caps_and_blank_filter_entries_are_all_reported_at_once()
    {
        var options = Valid();
        options.MaxLaunches = 0;
        options.MaxTotalTokens = -5;
        options.Filter = new() { Items = [" "], Types = [""] };

        Failures(options.Validate()).Select(v => v.Target).Order().ShouldBe(["Run:Filter:Items", "Run:Filter:Types", "Run:MaxLaunches", "Run:MaxTotalTokens"]);
    }

    [Fact]
    public void Role_prompt_template_with_valid_agent_adds_no_problem()
    {
        var options = Valid();
        options.Roles["r1"].Prompt = new() { Template = "T {item}" };

        options.Validate().ShouldBeOfType<Outcome<RunOptions>.Ok>();
    }
}
