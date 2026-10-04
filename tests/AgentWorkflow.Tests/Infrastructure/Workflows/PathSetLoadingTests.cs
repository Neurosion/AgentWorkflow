using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

// TC16, TC18 of AGENTWF-US-027-T3.
public class PathSetLoadingTests
{
    private const string Finish = "finish: {roles: dev, to: done}";

    private static string WithSets(string sets, string guards = "") =>
        Mutate(Minimal, Finish, guards.Length == 0 ? Finish : $"finish: {{roles: dev, to: done, guards: {{{guards}}}}}") + sets;

    [Fact]
    public void Path_sets_load_into_the_definition()
    {
        var loaded = Loaded(Parse(WithSets("\npath-sets:\n  docs: [\"docs/**\", \"*.md\"]\n  one: single/**\n")));

        loaded.Definition.PathSets["docs"].ShouldBe(["docs/**", "*.md"]);
        loaded.Definition.PathSets["one"].ShouldBe(["single/**"]);
    }

    [Fact]
    public void Definition_without_path_sets_has_none() =>
        Loaded(Parse(Minimal)).Definition.PathSets.ShouldBeEmpty();

    [Theory]
    [InlineData("scope-within", true)]
    [InlineData("scope-outside", false)]
    public void Scope_guards_resolve_by_name(string name, bool within)
    {
        var loaded = Loaded(Parse(WithSets("\npath-sets:\n  docs: [\"docs/**\"]\n", $"{name}: [docs]")));

        var guard = loaded.Guards.Resolve(new(name, ["docs"])).ShouldBeOfType<PathSetGuard>();
        guard.Name.ShouldBe(name);
        guard.Within.ShouldBe(within);
    }

    [Fact]
    public void Guard_naming_an_unknown_set_fails_load_naming_the_set()
    {
        var failures = Failures(Parse(WithSets("\npath-sets:\n  docs: [\"docs/**\"]\n", "scope-within: [nope]")));

        failures.ShouldContain(v => v.Message.Contains("'nope'", StringComparison.Ordinal));
    }

    [Fact]
    public void Guard_without_any_path_sets_declared_fails_load() =>
        Failures(Parse(WithSets("", "scope-outside: [docs]"))).ShouldContain(v => v.Message.Contains("'docs'", StringComparison.Ordinal));

    [Theory]
    [InlineData("scope-within: [a, b]")]
    [InlineData("scope-outside: null")]
    public void Scope_guard_needs_exactly_one_set_name(string guard) =>
        Failures(Parse(WithSets("\npath-sets:\n  a: [x]\n  b: [y]\n", guard))).ShouldNotBeEmpty();

    [Theory]
    [InlineData("\npath-sets:\n  docs: []\n")]
    [InlineData("\npath-sets:\n  docs: [\"\"]\n")]
    public void Empty_set_or_blank_pattern_fails_load(string sets) =>
        Failures(Parse(Minimal + sets)).ShouldNotBeEmpty();
}
