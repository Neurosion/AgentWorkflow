using AgentWorkflow.Application.Commands;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Commands;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Commands;

public class YamlCommandCatalogTests
{
    private static string Catalog(string body) => "commands:\n  c:\n" + string.Join('\n', body.Split('\n').Select(l => "    " + l));

    private static readonly CommandHost All = new(_ => "x", _ => true, true);

    private static YamlCommandCatalog Parsed(string body, CommandHost? host = null) =>
        ((Outcome<YamlCommandCatalog>.Ok)YamlCommandCatalog.Parse(Catalog(body), host ?? All)).Value;

    private static CommandSpec Loaded(string body)
    {
        var outcome = YamlCommandCatalog.Parse(Catalog(body), All);
        var failed = outcome as Outcome<YamlCommandCatalog>.Failed;
        failed.ShouldBeNull(string.Join("; ", failed?.Violations.Select(v => v.Message) ?? []));
        return ((Outcome<YamlCommandCatalog>.Ok)outcome).Value.Find("c")!;
    }

    private static IReadOnlyList<string> Problems(string body) =>
        YamlCommandCatalog.Parse(Catalog(body), All).ShouldBeOfType<Outcome<YamlCommandCatalog>.Failed>()
            .Violations.Select(v => v.Message).ToList();

    [Fact]
    public void Unless_exists_is_read_as_the_skip_path()
    {
        Loaded("executable: git\nunless:\n  exists: \"{worktree}/.git\"").SkipWhenExists.ShouldBe("{worktree}/.git");
        Loaded("executable: git").SkipWhenExists.ShouldBeNull();
    }

    [Fact]
    public void A_string_executable_runs_with_no_arguments_and_defaults()
    {
        var spec = Loaded("executable: dotnet");

        spec.Executable.ShouldBe("dotnet");
        spec.Args.ShouldBeEmpty();
        spec.Timeout.ShouldBe(TimeSpan.FromMinutes(2));
        spec.MaxOutput.ShouldBe(4000);
    }

    [Fact]
    public void Arguments_keep_order_and_conditions()
    {
        var spec = Loaded("""
            executable:
              name: git
              args:
                - merge
                - {if: message, args: [-m, "{message}"]}
                - {unless: message, args: [--no-edit]}
                - {if: {input: mode, equals: fast}, args: [--ff-only]}
                - "{ref}"
            inputs:
              ref: "(?!-)[a-z]+"
              message: {pattern: "(?!-)[a-z ]+", required: false}
              mode: {pattern: "fast|slow", default: slow}
            """);

        spec.Args.Select(a => (string.Join(' ', a.Templates), a.When)).ShouldBe(
        [
            ("merge", null),
            ("-m {message}", new ArgCondition("message", null, false)),
            ("--no-edit", new ArgCondition("message", null, true)),
            ("--ff-only", new ArgCondition("mode", "fast", false)),
            ("{ref}", null),
        ]);
    }

    [Fact]
    public void Inputs_are_required_unless_marked_optional_or_defaulted()
    {
        var spec = Loaded("""
            executable: git
            inputs:
              a: "(?!-)[a-z]+"
              b: {pattern: "(?!-)[a-z]+", required: false}
              c: {pattern: "(?!-)[a-z]+", default: x}
            """);

        spec.Inputs["a"].MustBeSupplied.ShouldBeTrue();
        spec.Inputs["b"].MustBeSupplied.ShouldBeFalse();
        spec.Inputs["c"].MustBeSupplied.ShouldBeFalse();
        spec.Inputs["c"].Default.ShouldBe("x");
    }

    [Fact]
    public void Env_entries_are_passthrough_literal_or_remapped()
    {
        var spec = Loaded("""
            executable: git
            env:
              - PATH
              - GIT_TERMINAL_PROMPT: "0"
              - GH_TOKEN: {from: AW_GH_TOKEN}
            """);

        spec.Env.ShouldBe([new("PATH", null, null), new("GIT_TERMINAL_PROMPT", "0", null), new("GH_TOKEN", null, "AW_GH_TOKEN")]);
    }

    [Theory]
    [InlineData("30s", 30)]
    [InlineData("2m", 120)]
    [InlineData("1h", 3600)]
    public void Timeout_is_a_duration(string text, int seconds) =>
        Loaded($"executable: git\ntimeout: {text}").Timeout.ShouldBe(TimeSpan.FromSeconds(seconds));

    [Fact]
    public void Timeout_that_is_not_a_duration_is_rejected() => Problems("executable: git\ntimeout: soon").ShouldNotBeEmpty();

    [Theory]
    [InlineData("bash")]
    [InlineData("cmd.exe")]
    [InlineData("pwsh")]
    public void Shells_are_rejected(string exe) => Problems($"executable: {exe}").ShouldContain(p => p.Contains("shell"));

    [Fact]
    public void A_placeholder_that_is_not_declared_is_rejected() =>
        Problems("executable: {name: git, args: [\"{nope}\"]}").ShouldContain(p => p.Contains("nope"));

    [Fact]
    public void An_optional_input_outside_a_guard_is_rejected() =>
        Problems("""
            executable: {name: git, args: ["{m}"]}
            inputs:
              m: {pattern: "(?!-)[a-z]+", required: false}
            """).ShouldContain(p => p.Contains("optional input 'm'"));

    [Fact]
    public void An_optional_input_under_its_own_guard_is_accepted() =>
        Loaded("""
            executable: {name: git, args: [{if: m, args: ["{m}"]}]}
            inputs:
              m: {pattern: "(?!-)[a-z]+", required: false}
            """);

    [Fact]
    public void A_negated_guard_does_not_license_using_the_input() =>
        Problems("""
            executable: {name: git, args: [{unless: m, args: ["{m}"]}]}
            inputs:
              m: {pattern: "(?!-)[a-z]+", required: false}
            """).ShouldNotBeEmpty();

    [Fact]
    public void A_condition_on_an_undeclared_input_is_rejected() =>
        Problems("executable: {name: git, args: [{if: ghost, args: [x]}]}").ShouldContain(p => p.Contains("ghost"));

    [Theory]
    [InlineData("[a-z-]+")]
    [InlineData(".*")]
    [InlineData("[")]
    public void Unsafe_or_invalid_patterns_are_rejected(string pattern) =>
        Problems($"executable: git\ninputs:\n  x: \"{pattern}\"").ShouldNotBeEmpty();

    [Fact]
    public void A_default_must_match_its_pattern() =>
        Problems("executable: git\ninputs:\n  x: {pattern: \"(?!-)[a-z]+\", default: \"9\"}").ShouldContain(p => p.Contains("default"));

    [Fact]
    public void An_input_cannot_shadow_a_built_in_variable() =>
        Problems("executable: git\ninputs:\n  branch: \"(?!-)[a-z]+\"").ShouldContain(p => p.Contains("built-in"));

    [Fact]
    public void A_missing_executable_leaves_the_command_unavailable_not_the_catalog_invalid()
    {
        var catalog = Parsed("executable: nope", All with { HasExecutable = _ => false });

        catalog.Find("c").ShouldBeNull();
        catalog.Missing("c").ShouldHaveSingleItem().ShouldContain("'nope' not found");
    }

    [Fact]
    public void A_remap_from_an_unset_server_variable_leaves_the_command_unavailable()
    {
        var catalog = Parsed("executable: git\nenv:\n  - GH_TOKEN: {from: AW_NOPE}", All with { Variable = _ => null });

        catalog.Missing("c").ShouldHaveSingleItem().ShouldContain("AW_NOPE");
    }

    [Fact]
    public void Using_repo_variables_without_a_repo_root_leaves_the_command_unavailable()
    {
        var catalog = Parsed("executable: {name: git, args: [-C, \"{repo}\", status]}", All with { HasRepo = false });

        catalog.Missing("c").ShouldHaveSingleItem().ShouldContain("Worktree:RepoRoot");
    }

    [Fact]
    public void An_available_command_reports_nothing_missing() => Parsed("executable: git").Missing("c").ShouldBeEmpty();

    [Fact]
    public void An_unknown_key_is_a_schema_violation() => Problems("executable: git\nparams: {}").ShouldNotBeEmpty();

    [Fact]
    public void Violations_carry_the_yaml_location() => Problems("executable: bash").ShouldContain(p => p.Contains("commands.c"));

    [Fact]
    public void An_unset_path_gives_an_empty_catalog() => AgentWorkflow.Mcp.Composition.CommandComposition.Catalog(null).Find("x").ShouldBeNull();
}
