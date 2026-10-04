using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Infrastructure.Scoping;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Sample;

namespace AgentWorkflow.Tests.Domain.Policy;

// TC11-TC15, TC17 of AGENTWF-US-027-T3: routing by the task's declared scope against a named path set.
public class PathSetGuardTests
{
    private static readonly string[] Docs = ["docs/**", "*.md"];

    private static IReadOnlyList<Violation> Check(bool within, string[] scope, params string[] set) =>
        Check(within, scope, new Sample { PathSets = { ["docs"] = set } }.Build());

    private static IReadOnlyList<Violation> Check(bool within, string[] scope, WorkflowDefinition definition)
    {
        var item = new WorkItem(new WorkItemId("T"), TaskType, "t", Backlog, scope: new FileScope(scope));
        var transition = ActionOf(definition, TaskType, Backlog);
        var context = new GuardContext(definition, Ctx(item), DevActor, transition, StageOutput.Parse("{}"), Now);
        return new PathSetGuard(new GlobMatcher(), "docs", within).Check(context);
    }

    [Fact]
    public void Within_passes_when_every_scope_glob_is_inside_the_set() =>
        Check(within: true, ["docs/guide.md", "docs/**", "README.md"], Docs).ShouldBeEmpty();

    [Fact]
    public void Within_fails_when_one_scope_glob_is_outside_the_set() =>
        Check(within: true, ["docs/guide.md", "src/Foo.cs"], Docs).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.GuardFailed);

    [Fact]
    public void Outside_passes_when_one_scope_glob_is_outside_the_set() =>
        Check(within: false, ["docs/guide.md", "src/Foo.cs"], Docs).ShouldBeEmpty();

    [Fact]
    public void Outside_fails_when_the_scope_is_entirely_inside_the_set() =>
        Check(within: false, ["docs/guide.md", "README.md"], Docs).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.GuardFailed);

    [Fact]
    public void Changing_the_set_definition_flips_the_result_with_no_code_change()
    {
        string[] scope = ["src/Foo.cs"];

        Check(within: true, scope, "docs/**").ShouldNotBeEmpty();
        Check(within: true, scope, "docs/**", "src/**").ShouldBeEmpty();
    }

    [Fact]
    public void Empty_scope_is_neither_within_nor_outside_so_it_never_takes_the_light_route() =>
        Check(within: true, [], Docs).ShouldNotBeEmpty();

    // Declared scope is judged as literal paths: a wildcard glob under a docs folder is within the folder pattern,
    // so patterns must also name extensions to keep code out of the light route.
    [Fact]
    public void Wildcard_code_glob_under_docs_is_within_a_folder_only_set() =>
        Check(within: true, ["docs/**/*.cs"], "docs/**").ShouldBeEmpty();

    [Fact]
    public void Wildcard_code_glob_under_docs_is_outside_an_extension_set() =>
        Check(within: true, ["docs/**/*.cs"], "docs/**/*.md").ShouldNotBeEmpty();

    [Fact]
    public void Unknown_set_name_fails_closed_instead_of_throwing()
    {
        var item = new WorkItem(new WorkItemId("T"), TaskType, "t", Backlog, scope: new FileScope(["docs/a.md"]));
        var definition = Definition;
        var context = new GuardContext(definition, Ctx(item), DevActor, ActionOf(definition, TaskType, Backlog), StageOutput.Parse("{}"), Now);

        new PathSetGuard(new GlobMatcher(), "docs", within: true).Check(context).ShouldNotBeEmpty();
    }

    [Fact]
    public void Guard_does_not_read_the_output() =>
        new PathSetGuard(new GlobMatcher(), "docs", within: true).ReadsOutput.ShouldBeFalse();
}
