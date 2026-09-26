using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Scoping;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Infrastructure.Scoping;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Scoping;

public class FileScopePolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly ActorId Dev = new("dev-1");
    private static readonly ItemTypeDefinition Task = TypeOf("task");
    private static readonly ItemTypeDefinition Story = TypeOf("story");

    private readonly FileScopePolicy _policy = new(new GlobMatcher());

    private static ItemTypeDefinition TypeOf(string name) =>
        ((Outcome<ItemTypeDefinition>.Ok)WorkflowYaml.Definition.TypeOf(new ItemTypeName(name))).Value;

    private static WorkItem Item(ItemTypeDefinition type, string[]? globs = null, Lease? lease = null) =>
        new(new WorkItemId("AW-US-1-T1"), type.Name, "Build it", type.Initial,
            scope: new FileScope(globs ?? ["src/A/**", "tests/A/**"]),
            lease: lease ?? new Lease(Dev, Now.AddHours(1)));

    private Violation Blocked(ItemTypeDefinition type, WorkItem item, string path, ActorId? actor = null) =>
        _policy.Check(type, item, actor ?? Dev, Now, path).ShouldBeOfType<Outcome<string>.Failed>().Violations.ShouldHaveSingleItem();

    // TP-120
    [Fact]
    public void Match_allows()
    {
        _policy.Check(Task, Item(Task), Dev, Now, "src/A/x.cs").ShouldBe(Outcome.Ok("src/A/x.cs"));
    }

    [Fact]
    public void No_match_is_out_of_scope_naming_path_and_every_glob()
    {
        var v = Blocked(Task, Item(Task), "src/B/x.cs");

        v.Code.ShouldBe(ViolationCode.OutOfScope);
        v.Message.ShouldContain("src/B/x.cs");
        v.Message.ShouldContain("src/A/**");
        v.Message.ShouldContain("tests/A/**");
    }

    // TP-121
    [Theory]
    [InlineData("../x")]
    [InlineData("/etc/x")]
    [InlineData("C:\\x")]
    [InlineData("C:x")]
    [InlineData("\\\\srv\\s\\x")]
    [InlineData("a/../../x")]
    public void Escaping_or_rooted_is_outside_root(string path)
    {
        Blocked(Task, Item(Task, ["**"]), path).Code.ShouldBe(ViolationCode.PathOutsideRoot);
    }

    [Fact]
    public void Dot_segments_collapse_before_matching()
    {
        _policy.Check(Task, Item(Task, ["a/c"]), Dev, Now, "a/./b/../c").ShouldBe(Outcome.Ok("a/c"));
    }

    // TP-122
    [Theory]
    [InlineData("src\\A\\x.cs")]
    [InlineData("src//A/x.cs")]
    public void Backslashes_and_double_slashes_normalize(string path)
    {
        _policy.Check(Task, Item(Task), Dev, Now, path).ShouldBe(Outcome.Ok("src/A/x.cs"));
    }

    // TP-123
    [Fact]
    public void Type_without_file_scope_is_no_file_scope()
    {
        Blocked(Story, Item(Story), "src/A/x.cs").Code.ShouldBe(ViolationCode.NoFileScope);
    }

    [Fact]
    public void Empty_scope_is_no_file_scope()
    {
        Blocked(Task, Item(Task, []), "src/A/x.cs").Code.ShouldBe(ViolationCode.NoFileScope);
    }

    [Fact]
    public void No_claim_other_holder_or_own_expired_is_no_file_scope()
    {
        var unleased = new WorkItem(new WorkItemId("AW-US-1-T1"), Task.Name, "Build it", Task.Initial, scope: new FileScope(["**"]));

        Blocked(Task, unleased, "src/A/x.cs").Code.ShouldBe(ViolationCode.NoFileScope);
        Blocked(Task, Item(Task, lease: new Lease(new ActorId("dev-2"), Now.AddHours(1))), "src/A/x.cs").Code.ShouldBe(ViolationCode.NoFileScope);
        Blocked(Task, Item(Task, lease: new Lease(Dev, Now)), "src/A/x.cs").Code.ShouldBe(ViolationCode.NoFileScope);
    }

    // TP-124
    [Fact]
    public void Case_mismatch_is_out_of_scope()
    {
        Blocked(Task, Item(Task), "SRC/A/x.cs").Code.ShouldBe(ViolationCode.OutOfScope);
    }

    // TP-125
    [Theory]
    [InlineData("./src/A/x.cs")]
    [InlineData("src/A/../A/x.cs")]
    [InlineData("src\\A\\x.cs")]
    [InlineData("src/./A//x.cs")]
    public void Matcher_only_sees_normalized_paths(string path)
    {
        var matcher = Substitute.For<IGlobMatcher>();
        new FileScopePolicy(matcher).Check(Task, Item(Task), Dev, Now, path);

        matcher.Received(1).IsMatch(Arg.Any<IReadOnlyList<string>>(), "src/A/x.cs");
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("/x")]
    [InlineData("")]
    public void Matcher_never_sees_rejected_paths(string path)
    {
        var matcher = Substitute.For<IGlobMatcher>();
        new FileScopePolicy(matcher).Check(Task, Item(Task), Dev, Now, path);

        matcher.DidNotReceiveWithAnyArgs().IsMatch(default!, default!);
    }

    // TP-128
    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("/")]
    [InlineData("src/A/")]
    [InlineData("src/A/x\0.cs")]
    [InlineData(null)]
    public void Empty_root_directory_or_nul_paths_are_blocked(string? path)
    {
        _policy.Check(Task, Item(Task, ["**"]), Dev, Now, path).ShouldBeOfType<Outcome<string>.Failed>();
    }
}
