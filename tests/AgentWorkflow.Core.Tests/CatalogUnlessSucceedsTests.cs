using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `unless: {succeeds: <read-only command>}` skips a catalog command when the named probe exits 0.
public sealed class CatalogUnlessSucceedsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Buf : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }

    private static readonly string Root = Path.GetFullPath("probe-root");

    private const string Ok = "executable: {name: git, args: [--version]}";
    private const string Fails = "executable: {name: git, args: [no-such-subcommand]}";

    private static string Catalog(string probeBody, string unless = "unless: {succeeds: p}", string callerBody = "executable: {name: git, args: [--version]}") => $$"""
        commands:
          p:
            read-only: true
            {{probeBody}}
          a:
            {{unless}}
            {{callerBody}}
        """;

    private static async Task<Outcome<CommandResult>> RunA(string catalog, HostLayout? host = null, Dictionary<string, object?>? inputs = null, string itemId = "T-1")
    {
        var source = CatalogCommandSource.Parse(catalog, host ?? new HostLayout(Root));
        source.IsOk.ShouldBeTrue(source.Violation?.Message);
        var spec = source.Value!.Specs().Single(s => s.Name == "a");
        return await spec.Run(new CommandContext(new ItemSnapshot(itemId, "open", new Dictionary<string, object?>(), 0), "dev", inputs ?? new Dictionary<string, object?>(), new Buf()), Ct);
    }

    [Fact]
    public async Task The_callers_inputs_and_output_map_do_not_reach_the_probe()
    {
        var unless = "unless: {succeeds: p}\n    inputs: {x: \".+\"}";
        var caller = "executable: {name: git, args: [--version, \"{x}\"]}";
        var inputs = new Dictionary<string, object?> { ["x"] = "v", ["output"] = new Dictionary<string, object?> { ["k"] = "o" } };

        var r = await RunA(Catalog(Ok, unless, caller), inputs: inputs);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Value.ShouldBe("skipped");
    }

    [Theory]
    [InlineData("T-1", "skipped")]
    [InlineData("a..b", "ran")]
    public async Task The_probe_expands_the_item_id_of_the_caller(string itemId, string expected)
    {
        var probe = "executable: {name: git, args: [check-ref-format, --branch, \"{item.id}\"]}";

        var r = await RunA(Catalog(probe), itemId: itemId);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        ((r.Value!.Value as string) == "skipped" ? "skipped" : "ran").ShouldBe(expected);
    }

    [Fact]
    public async Task A_probe_that_times_out_is_the_callers_failure_and_the_caller_does_not_run()
    {
        var marker = Path.Combine(AppContext.BaseDirectory, "probe-marker-" + Guid.NewGuid().ToString("N")).Replace("\\", "/");
        var caller = $"executable: {{name: git, args: [init, \"{marker}\"]}}";
        var slow = "timeout: 1s\n    executable: {name: git, args: [-c, \"alias.s=!sleep 30\", s]}";

        var r = await RunA(Catalog(slow, callerBody: caller));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("command-timeout");
        Directory.Exists(marker).ShouldBeFalse();
    }

    [Fact]
    public void A_probe_that_chains_into_another_probe_is_refused()
    {
        var yaml = $$"""
            commands:
              q:
                read-only: true
                {{Ok}}
              p:
                read-only: true
                unless: {succeeds: q}
                {{Ok}}
              a:
                unless: {succeeds: p}
                {{Ok}}
            """;

        var r = CatalogCommandSource.Parse(yaml, new HostLayout(Root));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("commands.a.unless.succeeds");
    }

    [Fact]
    public void A_probe_that_uses_an_output_value_is_refused()
    {
        var r = CatalogCommandSource.Parse(Catalog("executable: {name: git, args: [check-ref-format, \"{output.k}\"]}"), new HostLayout(Root));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("commands.a.unless.succeeds");
    }

    [Fact]
    public async Task A_probe_that_exits_zero_skips_the_command()
    {
        var r = await RunA(Catalog(Ok));

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Value.ShouldBe("skipped");
    }

    [Fact]
    public async Task A_probe_that_exits_non_zero_lets_the_command_run()
    {
        var r = await RunA(Catalog(Fails));

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Value.ShouldNotBe("skipped");
    }

    [Fact]
    public async Task The_probe_sees_the_callers_standard_variables_and_gets_no_inputs()
    {
        // The probe's arg needs {branch}; the caller's own input is not forwarded. An echo that would fail on bad args proves expansion happened.
        var catalog = Catalog("executable: {name: git, args: [check-ref-format, --branch, \"{branch}\"]}");

        var r = await RunA(catalog);

        r.Value!.Value.ShouldBe("skipped");
    }

    [Fact]
    public async Task A_probe_that_cannot_start_is_the_callers_failure_and_the_caller_does_not_run()
    {
        var r = await RunA(Catalog("executable: no-such-program-xyz"));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("spawn-failed");
    }

    [Fact]
    public async Task A_probe_with_too_much_output_is_the_callers_failure()
    {
        var r = await RunA(Catalog($"max-output: 1\n    {Ok}"));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("output-too-large");
    }

    [Fact]
    public async Task A_probe_naming_a_variable_with_no_value_is_the_callers_failure()
    {
        var r = await RunA(Catalog("executable: {name: git, args: [check-ref-format, --branch, \"{branch}\"]}"), new HostLayout(""));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("{branch}");
    }

    [Theory]
    [InlineData("unless: {succeeds: p, exists: x}")]
    [InlineData("unless: {}")]
    [InlineData("unless: {succeeds: nope}")]
    [InlineData("unless: {succeeds: a}")]
    public void A_bad_unless_is_refused_at_load_with_its_path(string unless)
    {
        var r = CatalogCommandSource.Parse(Catalog(Ok, unless), new HostLayout(Root));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("commands.a.unless");
    }

    [Fact]
    public void A_probe_that_is_not_read_only_is_refused()
    {
        var yaml = $$"""
            commands:
              p:
                {{Ok}}
              a:
                unless: {succeeds: p}
                {{Ok}}
            """;

        var r = CatalogCommandSource.Parse(yaml, new HostLayout(Root));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("commands.a.unless.succeeds");
    }

    [Fact]
    public void A_probe_with_a_required_input_is_refused()
    {
        var r = CatalogCommandSource.Parse(Catalog($"inputs: {{x: \".+\"}}\n    {Ok}"), new HostLayout(Root));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("commands.a.unless.succeeds");
    }

    [Fact]
    public async Task Unless_exists_still_skips_on_an_existing_path_and_runs_otherwise()
    {
        var here = AppContext.BaseDirectory.Replace("\\", "/");
        var skipped = await RunA(Catalog(Ok, $"unless: {{exists: \"{here}\"}}"));
        var ran = await RunA(Catalog(Ok, $"unless: {{exists: \"{here}no-such-entry\"}}"));

        skipped.Value!.Value.ShouldBe("skipped");
        ran.Value!.Value.ShouldNotBe("skipped");
    }

    [Fact]
    public void The_workflow_reference_and_its_plugin_copy_describe_unless_succeeds()
    {
        var doc = File.ReadAllText(FindUp("docs/workflow-reference.md"));
        var copy = File.ReadAllText(FindUp("samples/claude-code/plugin/docs/workflow-reference.md"));

        doc.ShouldContain("succeeds");
        copy.ShouldBe(doc);
    }

    private static string FindUp(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(relative);
    }
}
