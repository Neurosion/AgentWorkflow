using AgentWorkflow.Application.Views;
using AgentWorkflow.Cli.Orchestration.Options;
using AgentWorkflow.Cli.Orchestration.Prompt;
using Shouldly;
using ItemSnapshot = AgentWorkflow.Cli.Orchestration.Policy.ItemSnapshot;

namespace AgentWorkflow.Tests.Cli.Orchestration.Prompt;

public class PromptBuilderTests
{
    private static readonly DateTimeOffset At = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static ContextView View(Dictionary<string, string>? sections = null, params FeedbackView[] feedback) =>
        new("X-1", "task", "backlog", sections ?? [], null, feedback);

    private static Rendering Builder(string? template, Dictionary<string, string?>? roleTemplates = null) =>
        new(new RunOptions
        {
            Prompt = new PromptOptions { Template = template },
            Roles = (roleTemplates ?? []).ToDictionary(
                r => r.Key,
                r => new RoleOptions { Agent = "a", Prompt = new PromptOptions { Template = r.Value } }),
        });

    // Template choice plus variables plus combine: what the launcher does per prompt.
    private sealed class Rendering(RunOptions options)
    {
        public string Build(ContextView view, string role, Dictionary<string, string>? fields = null) =>
            PromptBuilder.Build(
                options.TemplateFor(role) ?? PromptBuilder.DefaultTemplate,
                PromptContext.Create(view, role, new ItemSnapshot(view.Id, view.Stage, fields), options.Prompt.Variables));
    }

    private static Rendering With(Action<RunOptions> configure, string? template = null)
    {
        var options = new RunOptions { Prompt = new PromptOptions { Template = template } };
        configure(options);
        return new(options);
    }

    [Fact]
    public void Build_is_pure_it_fills_only_from_the_given_variables()
    {
        var vars = new Dictionary<string, string> { ["a"] = "1", ["part:S"] = "text" };

        PromptBuilder.Build("{a} {b} {part:S} {part:T} {field:f}|", vars)
            .ShouldBe("1 {b} text (part 'T' not available) |");
        PromptBuilder.Build("{a}", vars).ShouldBe(PromptBuilder.Build("{a}", vars));
    }

    [Fact]
    public void User_variables_extend_the_built_ins_and_win_a_name_clash()
    {
        var r = With(o =>
        {
            o.Prompt.Variables["goal"] = "ship";
            o.Prompt.Variables["role"] = "boss";
        }, "{goal} {role} {item}");

        r.Build(View(), "dev").ShouldBe("ship boss X-1");
    }

    [Fact]
    public void Field_placeholder_reads_the_item_snapshot_and_a_missing_field_is_empty()
    {
        var r = With(_ => { }, "[{field:branch}][{field:nope}]");

        r.Build(View(), "dev", new() { ["branch"] = "feat/x" }).ShouldBe("[feat/x][]");
        r.Build(View(), "dev").ShouldBe("[][]");
    }

    [Fact]
    public void Template_file_is_read_once_and_used()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "From file {item}");
            var options = new RunOptions { Prompt = new PromptOptions { TemplateFile = file } };
            options.Validate().IsOk.ShouldBeTrue();
            File.WriteAllText(file, "changed");

            new Rendering(options).Build(View(), "dev").ShouldBe("From file X-1");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Missing_template_file_is_a_validation_violation_naming_its_key()
    {
        var options = new RunOptions { Prompt = new PromptOptions { TemplateFile = Path.Combine(Path.GetTempPath(), "aw-no-such-template.txt") } };

        var result = options.Validate();

        result.IsOk.ShouldBeFalse();
        result.Violations.ShouldContain(v => v.Target == "Run:Prompt:TemplateFile");
    }

    [Fact]
    public void Template_and_template_file_together_are_refused()
    {
        var options = new RunOptions { Prompt = new PromptOptions { Template = "x", TemplateFile = "y" } };

        options.Validate().Violations.ShouldContain(v => v.Target == "Run:Prompt:TemplateFile");
    }

    [Fact]
    public void Role_template_file_overrides_global_template()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "ROLE {item}");
            var options = new RunOptions
            {
                Prompt = new PromptOptions { Template = "GLOBAL" },
                Roles = { ["dev"] = new RoleOptions { Agent = "a", Prompt = new PromptOptions { TemplateFile = file } } },
                Agents = { ["a"] = new AgentOptions { Command = "c" } },
            };
            options.Validate().IsOk.ShouldBeTrue();

            options.TemplateFor("dev").ShouldBe("ROLE {item}");
            options.TemplateFor("other").ShouldBe("GLOBAL");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Configured_template_embeds_item_role_stage_and_prefetched_sections()
    {
        var view = View(new() { ["goal"] = "ship it", ["scope"] = "src/**" });

        var prompt = Builder("Item {item} ({type}) at {stage} as {role}:\n{context}").Build(view, "dev");

        prompt.ShouldBe("Item X-1 (task) at backlog as dev:\n## goal\nship it\n\n## scope\nsrc/**");
    }

    [Fact]
    public void Named_section_placeholder_embeds_only_that_section()
    {
        var view = View(new() { ["goal"] = "ship it", ["scope"] = "src/**" });

        Builder("Do: {part:goal}").Build(view, "dev").ShouldBe("Do: ship it");
    }

    [Fact]
    public void Missing_named_section_is_marked_not_thrown()
    {
        Builder("Do: {part:goal}").Build(View(), "dev").ShouldBe("Do: (part 'goal' not available)");
    }

    [Fact]
    public void No_sections_renders_context_as_none()
    {
        Builder("{context}").Build(View(), "dev").ShouldBe("(none)");
    }

    [Fact]
    public void Open_feedback_is_listed_with_its_findings()
    {
        var feedback = new FeedbackView("review", "changes-requested", "rev", At, "fix it", [new("Bad name", "rename x")]);

        var prompt = Builder("{feedback}").Build(View(null, feedback), "dev");

        prompt.ShouldBe("- review (changes-requested) by rev: fix it\n  - Bad name: rename x");
    }

    [Fact]
    public void No_feedback_renders_as_none()
    {
        Builder("{feedback}").Build(View(), "dev").ShouldBe("(none)");
    }

    [Fact]
    public void Substituted_text_is_not_expanded_again_and_unknown_placeholders_stay()
    {
        var view = View(new() { ["goal"] = "use {role} and {nope}" });

        Builder("{part:goal} | {other}").Build(view, "dev").ShouldBe("use {role} and {nope} | {other}");
    }

    [Fact]
    public void Default_template_names_item_tool_loop_and_includes_sections()
    {
        var prompt = Builder(null).Build(View(new() { ["goal"] = "ship it" }), "dev");

        prompt.ShouldContain("X-1");
        prompt.ShouldContain("dev");
        prompt.ShouldContain("ship it");
        prompt.ShouldNotContain("{");
    }

    [Fact]
    public void Blank_template_falls_back_to_default()
    {
        Builder("  ").Build(View(), "dev").ShouldBe(Builder(null).Build(View(), "dev"));
    }

    [Fact]
    public void Role_template_with_only_AcceptanceCriteria_placeholder_omits_Description()
    {
        var view = View(new() { ["description"] = "long story text", ["criteria"] = "must pass" });
        var builder = Builder("{part:description}", new() { ["code-reviewer"] = "{part:criteria}" });

        var prompt = builder.Build(view, "code-reviewer");

        prompt.ShouldBe("must pass");
        prompt.ShouldNotContain("long story text");
    }

    [Fact]
    public void Each_role_follows_its_own_template()
    {
        var builder = Builder(null, new() { ["dev"] = "DEV {item}", ["code-reviewer"] = "REV {item}" });

        builder.Build(View(), "dev").ShouldBe("DEV X-1");
        builder.Build(View(), "code-reviewer").ShouldBe("REV X-1");
    }

    [Fact]
    public void Role_template_substitutes_item_type_role_stage_context_feedback_like_global()
    {
        const string template = "{item}|{type}|{role}|{stage}|{context}|{feedback}";
        var feedback = new FeedbackView("review", "changes-requested", "rev", At, "fix it", [new("Bad name", "rename x")]);
        var view = View(new() { ["goal"] = "ship it" }, feedback);

        var viaRole = Builder(null, new() { ["code-reviewer"] = template }).Build(view, "code-reviewer");
        var viaGlobal = Builder(template).Build(view, "code-reviewer");

        viaRole.ShouldBe(viaGlobal);
        viaRole.ShouldBe("X-1|task|code-reviewer|backlog|## goal\nship it|- review (changes-requested) by rev: fix it\n  - Bad name: rename x");
    }

    [Fact]
    public void Role_template_section_placeholder_embeds_named_section()
    {
        Builder(null, new() { ["code-reviewer"] = "Do: {part:goal}" })
            .Build(View(new() { ["goal"] = "ship it" }), "code-reviewer").ShouldBe("Do: ship it");
    }

    [Fact]
    public void Role_template_missing_section_shows_not_available_text()
    {
        var role = Builder(null, new() { ["code-reviewer"] = "Do: {part:goal}" }).Build(View(), "code-reviewer");

        role.ShouldBe("Do: (part 'goal' not available)");
        role.ShouldBe(Builder("Do: {part:goal}").Build(View(), "code-reviewer"));
    }

    [Fact]
    public void Role_without_template_uses_global()
    {
        var builder = Builder("G {item}", new() { ["code-reviewer"] = "REV {item}", ["dev"] = null });

        builder.Build(View(), "dev").ShouldBe("G X-1");
        builder.Build(View(), "unmapped").ShouldBe("G X-1");
    }

    [Fact]
    public void No_role_no_global_uses_DefaultTemplate()
    {
        var expected = Builder(PromptBuilder.DefaultTemplate).Build(View(), "dev");

        Builder(null).Build(View(), "dev").ShouldBe(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t\n")]
    public void Blank_role_template_falls_to_global(string blank)
    {
        Builder("G {item}", new() { ["code-reviewer"] = blank }).Build(View(), "code-reviewer").ShouldBe("G X-1");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void Blank_role_and_blank_global_fall_to_default(string? blankGlobal)
    {
        var prompt = Builder(blankGlobal, new() { ["code-reviewer"] = " " }).Build(View(), "code-reviewer");

        prompt.ShouldBe(Builder(PromptBuilder.DefaultTemplate).Build(View(), "code-reviewer"));
        prompt.ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("G {item}")]
    public void Setting_reviewer_template_leaves_dev_prompt_unchanged(string? global)
    {
        var before = Builder(global).Build(View(), "dev");

        var after = Builder(global, new() { ["code-reviewer"] = "REV" }).Build(View(), "dev");

        after.ShouldBe(before);
    }

    [Fact]
    public void Role_and_global_templates_give_distinct_prompt_lengths()
    {
        var builder = Builder("GLOBAL TEMPLATE WITH MUCH MORE TEXT {item} {context}", new() { ["code-reviewer"] = "R {item}" });
        var view = View(new() { ["goal"] = "ship it" });

        var reviewer = builder.Build(view, "code-reviewer");
        var dev = builder.Build(view, "dev");

        reviewer.ShouldBe("R X-1");
        dev.ShouldBe("GLOBAL TEMPLATE WITH MUCH MORE TEXT X-1 ## goal\nship it");
        reviewer.Length.ShouldNotBe(dev.Length);
    }

    [Fact]
    public void Role_template_text_is_not_expanded_again_and_unknown_placeholders_stay()
    {
        var view = View(new() { ["goal"] = "use {role} and {nope}" });

        Builder(null, new() { ["code-reviewer"] = "{part:goal} | {other}" }).Build(view, "code-reviewer")
            .ShouldBe("use {role} and {nope} | {other}");
    }

    [Fact]
    public void Role_template_renders_none_for_no_feedback_and_no_sections()
    {
        Builder(null, new() { ["code-reviewer"] = "{feedback}/{context}" }).Build(View(), "code-reviewer")
            .ShouldBe("(none)/(none)");
    }
}
