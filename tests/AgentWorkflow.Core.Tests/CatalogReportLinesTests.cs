using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `report-lines:` appends the matching output lines to a command failure.
public sealed class CatalogReportLinesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Buf : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }

    private static readonly string Probe = Path.Combine(AppContext.BaseDirectory, "probe", OperatingSystem.IsWindows() ? "ProbeTool.exe" : "ProbeTool");

    private static string Command(string args, params string[] extra) =>
        string.Join('\n', [
            "commands:",
            "  c:",
            $"    executable: {{name: probe, args: [{args}]}}",
            "    env: [SystemRoot, DOTNET_ROOT, HOME, PATH]",
            .. extra.Select(line => "    " + line),
        ]);

    private static Outcome<CatalogCommandSource> Load(string catalog) =>
        CatalogCommandSource.Parse(catalog, new HostLayout(Path.GetTempPath()), name => name == "probe" ? Probe : name);

    private static async Task<Outcome<CommandResult>> Run(string catalog)
    {
        var source = Load(catalog);
        source.IsOk.ShouldBeTrue(source.Violation?.Message);
        var spec = source.Value!.Specs().Single(s => s.Name == "c");
        var context = new CommandContext(new ItemSnapshot("T-1", "open", new Dictionary<string, object?>(), 0), "dev", new Dictionary<string, object?>(), new Buf());
        return await spec.Run(context, Ct);
    }

    private const string Errors = "report-lines: '(?m)^.*error E\\d+.*$'";

    [Fact]
    public async Task A_failed_exit_lists_the_matching_stdout_lines_even_past_the_tail()
    {
        var noise = new string('x', 3000);
        var r = await Run(Command($"stderr, '', \"error E1 a\\n{noise}\\nerror E2 b\\n{noise}\", '1'", Errors));

        r.Violation!.Code.ShouldBe("command-failed");
        r.Violation.Message.ShouldEndWith(" matched: error E1 a | error E2 b");
    }

    [Fact]
    public async Task Stderr_lines_count_too()
    {
        var r = await Run(Command("stderr, 'error E9 z', '', '1'", Errors));

        r.Violation!.Message.ShouldEndWith(" matched: error E9 z");
    }

    [Fact]
    public async Task Only_the_first_20_lines_are_listed_each_cut_to_300_chars()
    {
        var lines = string.Join("\\n", Enumerable.Range(1, 25).Select(i => $"error E{i}" + (i == 1 ? new string('y', 400) : "")));
        var r = await Run(Command($"stderr, '', \"{lines}\", '1'", Errors));

        var matched = r.Violation!.Message[(r.Violation.Message.IndexOf(" matched: ", StringComparison.Ordinal) + 10)..].Split(" | ");
        matched.Length.ShouldBe(20);
        matched[0].Length.ShouldBe(300);
        matched[19].ShouldBe("error E20");
    }

    [Fact]
    public async Task An_expect_output_miss_lists_matches()
    {
        var r = await Run(Command("print, 'error E3 q'", "expect-output: 'total: [1-9]'", Errors));

        r.Violation!.Code.ShouldBe("command-failed");
        r.Violation.Message.ShouldEndWith(" matched: error E3 q");
    }

    [Fact]
    public async Task Oversized_output_lists_matches_in_what_was_captured()
    {
        var r = await Run(Command("print, 'error E4 ok but long'", "max-output: 12", Errors));

        r.Violation!.Code.ShouldBe("output-too-large");
        r.Violation.Message.ShouldEndWith(" matched: error E4 ok");
    }

    [Fact]
    public async Task No_matching_line_leaves_the_message_unchanged()
    {
        var r = await Run(Command("stderr, 'boom', '', '1'", Errors));

        r.Violation!.Message.ShouldBe("'c' exited with code 1. stderr: boom stdout: ");
    }

    [Fact]
    public async Task Success_is_not_affected()
    {
        var r = await Run(Command("print, 'error E5'", Errors));

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
    }

    [Theory]
    [InlineData("''")]
    [InlineData("'('")]
    public void A_blank_or_invalid_pattern_fails_the_parse(string pattern)
    {
        var r = Load(Command("print, 'x'", $"report-lines: {pattern}"));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("report-lines");
    }
}
