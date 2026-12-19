using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `{links.<kind>.branch}`: the branches of the item's relation targets of one kind, comma-joined, as one argument.
public sealed class CatalogLinksPlaceholderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Buf : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }

    // `git rev-parse --sq-quote` prints each argument single-quoted, so the output shows the argument boundaries.
    private static string Catalog(string arg) => $$"""
        commands:
          show:
            executable: {name: git, args: [rev-parse, --sq-quote, "{{arg}}"]}
        """;

    // No command here touches the disk, so the root only has to be absolute.
    private static readonly HostLayout Host = new(Path.GetFullPath("."), "task/{id}", "wt-{id}");

    private static async Task<Outcome<CommandResult>> Run(string catalog, ItemSnapshot item, HostLayout host)
    {
        var source = CatalogCommandSource.Parse(catalog, host);
        source.IsOk.ShouldBeTrue(source.Violation?.Message);
        var spec = source.Value!.Specs().Single();
        return await spec.Run(new CommandContext(item, "dev", new Dictionary<string, object?>(), new Buf()), Ct);
    }

    private static ItemSnapshot Item(params (string Kind, string[] Targets)[] links) =>
        new("S-1.3", "open", links.Length == 0 ? [] : new Dictionary<string, object?>
        {
            [Relations.Key] = links.ToDictionary(l => l.Kind, l => (object?)l.Targets.Cast<object?>().ToList()),
        }, 0);

    [Fact]
    public async Task Two_targets_give_their_branches_in_stored_order_as_one_argument()
    {
        var r = await Run(Catalog("{links.depends-on.branch}"), Item(("depends-on", ["S-1.c", "S-1.a"])), Host);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Value.ShouldBe("'task/S-1.c,task/S-1.a'");
    }

    [Fact]
    public async Task A_kind_with_no_target_gives_an_empty_argument_not_a_missing_value()
    {
        var other = await Run(Catalog("{links.depends-on.branch}"), Item(("relates-to", ["S-1.a"])), Host);
        var none = await Run(Catalog("{links.depends-on.branch}"), Item(), Host);

        other.IsOk.ShouldBeTrue(other.Violation?.Message);
        other.Value!.Value.ShouldBe("''");
        none.IsOk.ShouldBeTrue(none.Violation?.Message);
        none.Value!.Value.ShouldBe("''");
    }

    [Fact]
    public async Task Any_kind_resolves_on_demand()
    {
        var r = await Run(Catalog("{links.blocks.branch}"), Item(("blocks", ["S-9"]), ("depends-on", ["S-1.a"])), Host);

        r.Value!.Value.ShouldBe("'task/S-9'");
    }

    [Fact]
    public async Task Without_a_repo_root_it_fails_like_branch()
    {
        var links = await Run(Catalog("{links.depends-on.branch}"), Item(("depends-on", ["S-1.a"])), new HostLayout(""));
        var own = await Run(Catalog("{branch}"), Item(("depends-on", ["S-1.a"])), new HostLayout(""));

        links.IsOk.ShouldBeFalse();
        links.Violation!.Code.ShouldBe("invalid-input");
        links.Violation.Message.ShouldBe("'show' needs {links.depends-on.branch}, which has no value here.");
        own.Violation!.Message.ShouldBe("'show' needs {branch}, which has no value here.");
    }

    [Fact]
    public void It_loads_in_args_working_directory_and_with_values()
    {
        var catalog = """
            commands:
              c:
                working-directory: "{links.depends-on.branch}"
                executable: {name: git, args: [status, "{links.depends-on.branch}"]}
            """;

        CatalogCommandSource.Parse(catalog, Host).IsOk.ShouldBeTrue();
        CatalogCommandSource.UnknownVariable("x={links.depends-on.branch}").ShouldBeNull();
    }

    [Theory]
    [InlineData("links.")]
    [InlineData("links.depends-on")]
    [InlineData("links..branch")]
    [InlineData("links.depends-on.worktree")]
    [InlineData("links.depends-on.branch.x")]
    [InlineData("links.a.b.branch")]
    public void Malformed_forms_are_unknown(string name)
    {
        CatalogCommandSource.UnknownVariable("{" + name + "}").ShouldBe(name);
        var load = CatalogCommandSource.Parse(Catalog("{" + name + "}"), Host);
        load.IsOk.ShouldBeFalse();
        load.Violation!.Message.ShouldContain("unknown placeholder");
    }

    [Fact]
    public async Task The_catalog_does_not_split_the_list()
    {
        var r = await Run(Catalog("{links.depends-on.branch}"), Item(("depends-on", ["S-1.a", "S-1.b"])), Host);

        r.Value!.Value.ShouldBe("'task/S-1.a,task/S-1.b'");
    }

    [Fact]
    public async Task A_failure_hint_with_the_placeholder_is_left_out()
    {
        var catalog = """
            commands:
              show:
                hint: "deps {links.depends-on.branch}."
                executable: {name: git, args: [check-ref-format, --branch, "-"]}
            """;

        var r = await Run(catalog, Item(("depends-on", ["S-1.a"])), Host);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldNotContain("deps");
        r.Violation.Message.ShouldNotContain("{links");
    }

    [Fact]
    public async Task A_links_field_makes_no_field_placeholder()
    {
        var r = await Run(Catalog("{field.links}"), Item(("depends-on", ["S-1.a"])), Host);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("{field.links}");
    }
}
