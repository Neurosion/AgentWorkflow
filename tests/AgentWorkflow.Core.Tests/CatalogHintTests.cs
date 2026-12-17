using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `hint:` leads the message of a failed catalog command with where the thing is and which step creates it.
public sealed class CatalogHintTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Buf : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }

    private static readonly string Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "hint-root"));

    private static string Catalog(string hint, string args = "check-ref-format, --branch, bad..ref", string inputs = "") => $$"""
        commands:
          c:
            {{hint}}
            {{inputs}}
            executable: {name: git, args: [{{args}}]}
        """;

    private static async Task<Outcome<CommandResult>> Run(string catalog, Dictionary<string, object?>? inputs = null)
    {
        var source = CatalogCommandSource.Parse(catalog, new HostLayout(Root));
        source.IsOk.ShouldBeTrue(source.Violation?.Message);
        var spec = source.Value!.Specs().Single();
        return await spec.Run(new CommandContext(new ItemSnapshot("T-1", "open", new Dictionary<string, object?>(), 0), "dev", inputs ?? new Dictionary<string, object?>(), new Buf()), Ct);
    }

    private static async Task<string> Plain() => (await Run(Catalog(""))).Violation!.Message;

    [Fact]
    public async Task A_hint_leads_the_message_of_a_failure_and_keeps_its_code()
    {
        var plain = await Run(Catalog(""));

        var r = await Run(Catalog("hint: \"Cannot create worktree {worktree} (branch {branch}); step 'c' failed.\""));

        r.Violation!.Code.ShouldBe(plain.Violation!.Code);
        r.Violation.Message.ShouldBe($"Cannot create worktree {Path.Combine(Root, "agents", "worktrees", "T-1")} (branch task/T-1); step 'c' failed. {plain.Violation.Message}");
    }

    [Fact]
    public async Task Without_a_hint_the_message_is_unchanged_and_a_success_shows_none()
    {
        var plain = await Plain();
        plain.ShouldNotBeNullOrEmpty();

        var ok = await Run(Catalog("hint: \"never shown\"", "--version"));

        ok.IsOk.ShouldBeTrue(ok.Violation?.Message);
        ok.Value!.Value.ShouldNotBe("never shown");
    }

    [Fact]
    public async Task All_four_standard_variables_expand()
    {
        var r = await Run(Catalog("hint: \"{repo}|{branch}|{worktree}|{item.id}\""));

        r.Violation!.Message.ShouldStartWith($"{Root}|task/T-1|{Path.Combine(Root, "agents", "worktrees", "T-1")}|T-1 ");
    }

    [Theory]
    [InlineData("{nope}")]
    [InlineData("{input.x}")]
    [InlineData("{env.PATH}")]
    [InlineData("{field.title}")]
    [InlineData("{output.x}")]
    public async Task A_hint_naming_anything_but_the_standard_variables_is_ignored_and_the_original_message_stands(string name)
    {
        var plain = await Plain();

        var r = await Run(Catalog($"hint: \"see {name}\""));

        r.Violation!.Message.ShouldBe(plain);
    }

    [Fact]
    public async Task A_hint_never_expands_an_input_value()
    {
        var plain = await Plain();

        var r = await Run(Catalog("hint: \"who is {who}\"", "check-ref-format, --branch, bad..ref", "inputs: {who: \".+\"}"), new() { ["who"] = "mallory" });

        r.Violation!.Message.ShouldBe(plain);
    }

    [Fact]
    public void A_non_text_hint_is_refused_at_load_with_its_path()
    {
        var r = CatalogCommandSource.Parse(Catalog("hint: {a: b}"), new HostLayout(Root));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("commands.c.hint");
    }

    [Fact]
    public void A_blank_hint_is_refused_at_load()
    {
        CatalogCommandSource.Parse(Catalog("hint: \"  \""), new HostLayout(Root)).IsOk.ShouldBeFalse();
        CatalogCommandSource.Parse(Catalog("hint: \"fine\""), new HostLayout(Root)).IsOk.ShouldBeTrue();
    }
}
