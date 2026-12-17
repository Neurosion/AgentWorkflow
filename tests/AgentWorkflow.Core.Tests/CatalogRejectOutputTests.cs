using System.Diagnostics;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `reject-output:` fails a command whose stdout matches the pattern, whatever its exit code.
public sealed class CatalogRejectOutputTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Buf : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }

    private static readonly string Probe = Path.Combine(AppContext.BaseDirectory, "probe", OperatingSystem.IsWindows() ? "ProbeTool.exe" : "ProbeTool");

    private static string Command(string name, string args, params string[] extra) =>
        string.Join('\n', [
            $"  {name}:",
            $"    executable: {{name: probe, args: [{args}]}}",
            "    env: [SystemRoot, DOTNET_ROOT, HOME, PATH]",
            .. extra.Select(line => "    " + line),
        ]);

    private static string Reject(string pattern, string message) =>
        $"reject-output: {{pattern: '{pattern}', message: '{message}'}}";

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

    private static string Rejected(string name, int exit, string message, string found) =>
        $"'{name}' exited with code {exit} but its output matches reject-output: {message} Found: {found}";

    [Fact]
    public async Task A_valid_reject_output_loads_and_leaves_clean_output_alone()
    {
        var r = await Run(Catalog(Command("c", "print, 'all fine'", Reject("LOST", "gone."))));

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Value.ShouldBe("all fine");
    }

    [Theory]
    [InlineData("reject-output: {message: 'm'}", "commands.c.reject-output.pattern")]
    [InlineData("reject-output: {pattern: 'p'}", "commands.c.reject-output.message")]
    [InlineData("reject-output: {pattern: ' ', message: 'm'}", "commands.c.reject-output.pattern")]
    [InlineData("reject-output: {pattern: 'p', message: ' '}", "commands.c.reject-output.message")]
    [InlineData("reject-output: {pattern: 'p', message: 'm', foo: x}", "commands.c.reject-output.foo")]
    [InlineData("reject-output: {pattern: '(', message: 'm'}", "commands.c.reject-output.pattern")]
    [InlineData("reject-output: LOST", "commands.c.reject-output")]
    [InlineData("reject-output: [a, b]", "commands.c.reject-output")]
    public void An_unusable_reject_output_is_refused_at_load_with_its_path(string value, string path)
    {
        var r = Load(Catalog(Command("c", "print, x", value)));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("invalid-value");
        r.Violation.Message.ShouldContain(path);
    }

    [Fact]
    public async Task Without_reject_output_a_command_behaves_as_before()
    {
        var r = await Run(Catalog(Command("c", "print, 'LOST everything'")));

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Value.ShouldBe("LOST everything");
    }

    [Fact]
    public async Task A_match_with_exit_0_is_command_failed_and_names_the_match()
    {
        var r = await Run(Catalog(Command("c", "print, \"ok\\nLOST B here\\nok\"", Reject("LOST \\w", "gone."))));

        r.Violation!.Code.ShouldBe("command-failed");
        r.Violation.Message.ShouldBe(Rejected("c", 0, "gone.", "LOST B"));
    }

    [Fact]
    public async Task The_reject_message_leads_over_the_exit_code_failure()
    {
        var r = await Run(Catalog(Command("c", "stderr, '', 'LOST B', '1'", Reject("LOST \\w", "gone."))));

        r.Violation!.Code.ShouldBe("command-failed");
        r.Violation.Message.ShouldBe(Rejected("c", 1, "gone.", "LOST B"));
    }

    [Fact]
    public async Task Several_matches_are_named_in_output_order()
    {
        var r = await Run(Catalog(Command("c", "print, \"LOST B\\nLOST C\"", Reject("LOST \\w", "gone."))));

        r.Violation!.Message.ShouldBe(Rejected("c", 0, "gone.", "LOST B; LOST C"));
    }

    [Fact]
    public async Task The_found_text_is_capped_at_1_KiB()
    {
        var stdout = string.Join("\\n", Enumerable.Range(0, 200).Select(i => $"LOST{i:D4}"));

        var r = await Run(Catalog(Command("c", $"print, \"{stdout}\"", Reject("LOST\\d+", "gone."), "max-output: 100000")));

        r.Violation!.Message.ShouldStartWith("'c' exited with code 0 but its output matches reject-output: gone. Found: ...");
        r.Violation.Message.ShouldEndWith("LOST0199");
        r.Violation.Message.Length.ShouldBeLessThan(1200);
    }

    [Fact]
    public async Task No_match_leaves_the_expect_output_check_in_charge()
    {
        var missing = await Run(Catalog(Command("c", "print, 'total: 3'", Reject("LOST", "gone."), "expect-output: 'never'")));
        var present = await Run(Catalog(Command("c", "print, 'total: 3'", Reject("LOST", "gone."), "expect-output: 'total'")));

        missing.Violation!.Message.ShouldStartWith("'c' exited with code 0 but its output has no match for expect-output 'never'.");
        present.IsOk.ShouldBeTrue(present.Violation?.Message);
    }

    [Fact]
    public async Task A_catastrophic_reject_pattern_fails_closed_in_bounded_time()
    {
        var stdout = new string('a', 40) + "!";
        var watch = Stopwatch.StartNew();

        var r = await Run(Catalog(Command("c", $"print, '{stdout}'", Reject("(a+)+$", "gone."))));

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        r.Violation!.Code.ShouldBe("command-failed");
        r.Violation.Message.ShouldBe("'c' reject-output check on its output timed out.");
    }

    [Fact]
    public async Task Oversized_stdout_stays_output_too_large_even_when_it_matches()
    {
        var r = await Run(Catalog(Command("c", "print, 'LOST B and more'", Reject("LOST", "gone."), "max-output: 8")));

        r.Violation!.Code.ShouldBe("output-too-large");
    }

    [Fact]
    public async Task A_probe_whose_output_is_rejected_does_not_skip_the_caller()
    {
        var catalog = Catalog(
            Command("p", "print, 'LOST B'", "read-only: true", Reject("LOST", "gone.")),
            Command("c", "print, ran", "unless: {succeeds: p}"));

        var r = await Run(catalog);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Value.ShouldBe("ran");
    }

    [Fact]
    public async Task A_match_on_stderr_only_is_not_rejected()
    {
        var r = await Run(Catalog(Command("c", "stderr, 'LOST B', 'fine'", Reject("LOST", "gone."))));

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Value.ShouldBe("fine");
    }
}
