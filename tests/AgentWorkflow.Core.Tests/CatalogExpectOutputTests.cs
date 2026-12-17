using System.Diagnostics;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `expect-output:` fails a command that exits 0 unless its stdout matches the pattern.
public sealed class CatalogExpectOutputTests
{
    private const string Total = @"total:\s*[1-9]";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Buf : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }

    private static readonly string Probe = Path.Combine(AppContext.BaseDirectory, "probe", OperatingSystem.IsWindows() ? "ProbeTool.exe" : "ProbeTool");

    // `args` is a YAML flow list body; `extra` is further command keys, one per line.
    private static string Command(string name, string args, params string[] extra) =>
        string.Join('\n', [
            $"  {name}:",
            $"    executable: {{name: probe, args: [{args}]}}",
            "    env: [SystemRoot, DOTNET_ROOT, HOME, PATH]",
            .. extra.Select(line => "    " + line),
        ]);

    private static string Expect(string pattern) => $"expect-output: '{pattern}'";

    private static string Catalog(params string[] commands) => "commands:\n" + string.Join('\n', commands);

    private static Outcome<CatalogCommandSource> Load(string catalog) =>
        CatalogCommandSource.Parse(catalog, new HostLayout(Path.GetTempPath()), name => name == "probe" ? Probe : name);

    private static async Task<Outcome<CommandResult>> Run(string catalog, string name = "c")
    {
        var source = Load(catalog);
        source.IsOk.ShouldBeTrue(source.Violation?.Message);
        var spec = source.Value!.Specs().Single(s => s.Name == name);
        var context = new CommandContext(new ItemSnapshot("T-1", "open", new Dictionary<string, object?>(), 0), "dev", new Dictionary<string, object?>(), new Buf());
        return await spec.Run(context, Ct);
    }

    private static string NoMatch(string name, string pattern, string stdout) =>
        $"'{name}' exited with code 0 but its output has no match for expect-output '{pattern}'. stdout: {stdout}";

    [Fact]
    public async Task Matching_stdout_with_exit_0_succeeds()
    {
        var r = await Run(Catalog(Command("c", "print, 'total: 3'", Expect(Total))));

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Value.ShouldBe("total: 3");
    }

    [Fact]
    public async Task Unmatched_stdout_with_exit_0_is_command_failed()
    {
        var r = await Run(Catalog(Command("c", "print, 'total: 0'", Expect(Total))));

        r.Violation!.Code.ShouldBe("command-failed");
        r.Violation.Message.ShouldBe(NoMatch("c", Total, "total: 0"));
    }

    [Fact]
    public async Task A_non_zero_exit_is_reported_before_the_output_check()
    {
        var r = await Run(Catalog(Command("c", "stderr, '', 'total: 3', '2'", Expect(Total))));

        r.Violation!.Code.ShouldBe("command-failed");
        r.Violation.Message.ShouldBe("'c' exited with code 2. stderr:  stdout: total: 3");
    }

    [Fact]
    public async Task A_match_on_stderr_only_does_not_count()
    {
        var r = await Run(Catalog(Command("c", "stderr, 'total: 3', ''", Expect(Total))));

        r.Violation!.Code.ShouldBe("command-failed");
        r.Violation.Message.ShouldBe(NoMatch("c", Total, ""));
    }

    [Fact]
    public async Task Without_expect_output_empty_stdout_succeeds()
    {
        var r = await Run(Catalog(Command("c", "print, ''")));

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Value.ShouldBe("");
    }

    [Theory]
    [InlineData("'(unclosed'")]
    [InlineData("[a, b]")]
    [InlineData("{a: b}")]
    [InlineData("''")]
    [InlineData("'  '")]
    public void An_unusable_expect_output_is_refused_at_load_with_its_path(string value)
    {
        var r = Load(Catalog(Command("c", "print, x", "expect-output: " + value)));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("invalid-value");
        r.Violation.Message.ShouldContain("commands.c.expect-output");
    }

    [Fact]
    public async Task A_hint_leads_an_unmatched_output_failure()
    {
        var r = await Run(Catalog(Command("c", "print, 'total: 0'", Expect(Total), "hint: 'Fix X.'")));

        r.Violation!.Code.ShouldBe("command-failed");
        r.Violation.Message.ShouldBe("Fix X. " + NoMatch("c", Total, "total: 0"));
    }

    [Fact]
    public async Task A_probe_with_unmatched_output_does_not_skip_the_caller()
    {
        var catalog = Catalog(
            Command("p", "print, 'total: 0'", "read-only: true", Expect(Total)),
            Command("c", "print, ran", "unless: {succeeds: p}"));

        var r = await Run(catalog);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Value.ShouldBe("ran");
    }

    [Fact]
    public async Task A_catastrophic_pattern_fails_closed_in_bounded_time()
    {
        var stdout = new string('a', 40) + "!";
        var watch = Stopwatch.StartNew();

        var r = await Run(Catalog(Command("c", $"print, '{stdout}'", Expect("(a+)+$"))));

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        r.Violation!.Code.ShouldBe("command-failed");
        r.Violation.Message.ShouldBe(NoMatch("c", "(a+)+$", stdout));
    }

    [Fact]
    public async Task The_pattern_is_searched_for_not_full_matched()
    {
        var r = await Run(Catalog(Command("c", "print, \"one\\ntwo\\ntotal: 2\\nfour\\nfive\"", Expect(Total))));

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
    }

    [Theory]
    [InlineData("TOTAL", false)]
    [InlineData("(?i)TOTAL", true)]
    public async Task Case_is_ignored_only_when_the_pattern_says_so(string pattern, bool ok)
    {
        var r = await Run(Catalog(Command("c", "print, 'total: 1'", Expect(pattern))));

        r.IsOk.ShouldBe(ok, r.Violation?.Message);
    }

    [Fact]
    public async Task Oversized_stdout_stays_output_too_large_even_when_it_matches()
    {
        var r = await Run(Catalog(Command("c", "print, 'total: 3 and more'", Expect(Total), "max-output: 8")));

        r.Violation!.Code.ShouldBe("output-too-large");
    }
}
