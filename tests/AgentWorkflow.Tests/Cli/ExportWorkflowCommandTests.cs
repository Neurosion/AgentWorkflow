using System.Text;
using System.Text.Json;
using AgentWorkflow.Cli;
using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Flows;
using Json.Schema;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

// export-workflow: loads a definition like validate-workflow and writes the versioned JSON export, with no vault or token config.
public sealed class ExportWorkflowCommandTests : IDisposable
{
    private static readonly string Samples = Path.Combine(SourceTree.Root, "samples");
    private static readonly string Kanban = Path.Combine(Samples, "kanban.workflow.yaml");
    private static readonly string Fixtures = Path.Combine(SourceTree.Root, "tests", "fixtures", "workflow-export");

    private static readonly JsonSchema Contract =
        JsonSchema.FromText(File.ReadAllText(Path.Combine(SourceTree.Root, "schemas", "agentworkflow-workflow-export.schema.json")), new BuildOptions { SchemaRegistry = new SchemaRegistry() });

    private readonly string _dir = Directory.CreateTempSubdirectory("agentworkflow-export-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string In(params string[] parts) => Path.Combine([_dir, .. parts]);

    private static IHost Build(string[] args) => ValidateHost.CreateBuilder(args).Build();

    private static async Task<(int Exit, string Out, string Err)> Run(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await ExportWorkflowCommand.RunAsync(() => Build(args), stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static bool Valid(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Contract.Evaluate(doc.RootElement).IsValid;
    }

    // A workflow with no id and no schema or command references, so it loads wherever it is copied.
    private string Minimal(string name)
    {
        File.WriteAllText(In(name), """
            roles: [dev]
            types:
              story:
                initial: open
                states:
                  open:
                    actions:
                      go: {roles: dev, to: done}
                  done: {}
            """);
        return In(name);
    }

    private string[] Files() => [.. Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(_dir, f)).Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData(new[] { "export-workflow" }, true)]
    [InlineData(new[] { "export-workflow", "--file", "x" }, true)]
    [InlineData(new[] { "diagram" }, false)]
    [InlineData(new string[] { }, false)]
    public void Matches_only_the_export_workflow_verb(string[] args, bool expected) =>
        ExportWorkflowCommand.Matches(args).ShouldBe(expected);

    [Fact]
    public void Options_strips_the_leading_verb() =>
        ExportWorkflowCommand.Options(["export-workflow", "--file", "x.yaml"]).ShouldBe(["--file", "x.yaml"]);

    [Fact]
    public void The_usage_row_is_listed_in_the_cli_reference() =>
        CliReference.Commands.ShouldContain(c => c.Name == "export-workflow" && c.Usage == "usage: " + ExportWorkflowCommand.Usage);

    // TC-D2
    [Theory]
    [InlineData("flows/my.workflow.yaml", "flows/my.workflow.json")]
    [InlineData("flows/my.yml", "flows/my.json")]
    [InlineData("flows/my-flow", "flows/my-flow.json")]
    [InlineData("flows/MY.YAML", "flows/MY.json")]
    [InlineData("flows/my.v2", "flows/my.v2.json")]
    public void Without_out_the_json_lands_beside_the_input(string file, string expected) =>
        ExportWorkflowCommand.OutputPath(file.Replace('/', Path.DirectorySeparatorChar), null).ShouldBe(expected.Replace('/', Path.DirectorySeparatorChar));

    [Fact]
    public void An_explicit_out_is_used_as_given() =>
        ExportWorkflowCommand.OutputPath("a.yaml", "out/k.json").ShouldBe("out/k.json");

    // TC-D1: only the fixture, its schemas and a catalog in a folder; nothing from the source checkout.
    [Fact]
    public async Task A_workflow_folder_alone_exports_to_a_contract_valid_file_with_its_explanation_text()
    {
        File.Copy(Path.Combine(Fixtures, "explain.workflow.yaml"), In("explain.workflow.yaml"));
        Directory.CreateDirectory(In("schemas"));
        foreach (var schema in Directory.EnumerateFiles(Path.Combine(Fixtures, "schemas")))
        {
            File.Copy(schema, In("schemas", Path.GetFileName(schema)));
        }

        File.WriteAllText(In("commands.yaml"), "commands:\n  noop:\n    executable: {name: dotnet, args: [--version]}\n    timeout: 1m\n");
        var before = Files();

        var (exit, stdout, stderr) = await Run("--file", In("explain.workflow.yaml"), "--commands", In("commands.yaml"));

        exit.ShouldBe(0, stderr);
        stderr.ReplaceLineEndings("\n").TrimEnd().Split('\n').ShouldAllBe(l => l.StartsWith("warning pattern-unanchored: "));
        stdout.ShouldBe($"Wrote {In("explain.workflow.json")}{Environment.NewLine}");
        Files().Except(before).ShouldBe(["explain.workflow.json"]);
        var json = File.ReadAllText(In("explain.workflow.json"));
        Valid(json).ShouldBeTrue();
        var doc = JsonDocument.Parse(json).RootElement;
        doc.GetProperty("workflow").GetProperty("id").GetString().ShouldBe("Explain (Fixture)");
        doc.GetProperty("parts").EnumerateArray().First().GetProperty("title").GetString().ShouldBe("Title <script>&'");
    }

    // F2
    [Theory]
    [InlineData("nested/x.workflow.yaml")]
    [InlineData("nested/deep/../x.workflow.yaml")]
    public async Task The_export_source_is_the_file_name_and_text_with_no_bom_and_lf_line_ends(string relative)
    {
        Directory.CreateDirectory(In("nested", "deep"));
        var original = File.ReadAllText(Minimal("m.yaml")).ReplaceLineEndings("\n");
        File.Delete(In("m.yaml"));
        var file = In(relative.Replace('/', Path.DirectorySeparatorChar));
        File.WriteAllBytes(file, [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(original.Replace("\n", "\r\n"))]);

        var (exit, _, stderr) = await Run("--file", file, "--out", In("y.json"));

        exit.ShouldBe(0, stderr);
        var doc = JsonDocument.Parse(File.ReadAllText(In("y.json"))).RootElement;
        doc.GetProperty("sourceFile").GetString().ShouldBe("x.workflow.yaml");
        doc.GetProperty("source").GetString().ShouldBe(original);
    }

    // TC-D3
    [Fact]
    public async Task A_relative_out_resolves_against_the_working_directory()
    {
        var folder = $"agentworkflow-rel-{Guid.NewGuid():N}";
        Directory.CreateDirectory(folder);
        try
        {
            var relative = Path.Combine(folder, "kanban.json");

            var (exit, stdout, _) = await Run("--file", Kanban, "--out", relative);

            exit.ShouldBe(0);
            File.Exists(relative).ShouldBeTrue();
            stdout.ShouldBe($"Wrote {Path.GetFullPath(relative)}{Environment.NewLine}");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // TC-D4
    [Fact]
    public async Task An_existing_target_is_replaced_on_success()
    {
        File.WriteAllText(In("k.json"), "old");

        var (exit, _, _) = await Run("--file", Kanban, "--out", In("k.json"));

        exit.ShouldBe(0);
        Valid(File.ReadAllText(In("k.json"))).ShouldBeTrue();
        Files().ShouldBe(["k.json"]);
    }

    // TC-D5
    [Fact]
    public async Task Lint_warnings_go_to_stderr_and_do_not_fail_the_export()
    {
        File.WriteAllText(In("out.json"), """{"type": "object", "additionalProperties": false, "properties": {"a": {"description": "d", "type": "string", "maxLength": 9}}}""");
        File.WriteAllText(In("lint.workflow.yaml"), """
            roles: [dev, human]
            parts:
              title: {type: string, pattern: "[a-z]"}
            types:
              story:
                initial: open
                states:
                  open:
                    actions:
                      claim: {roles: dev, lease: PT1H}
                      finish: {roles: dev, to: done, output: {schema: out.json}, if: {lease-claimed-by: true}, do: [lease-release]}
                  done: {}
            """);

        var (exit, stdout, stderr) = await Run("--file", In("lint.workflow.yaml"));

        exit.ShouldBe(0, stderr);
        stderr.ShouldStartWith("warning ");
        stderr.ShouldContain("pattern-unanchored");
        File.Exists(In("lint.workflow.json")).ShouldBeTrue();
        stdout.ShouldBe($"Wrote {In("lint.workflow.json")}{Environment.NewLine}");
    }

    // TC-D6
    [Fact]
    public async Task The_repo_root_never_reaches_the_file()
    {
        var root = Directory.CreateTempSubdirectory("agentworkflow-root-").FullName;
        try
        {
            var (exit, _, _) = await Run("--file", Path.Combine(Samples, "default.workflow.yaml"), "--commands", Path.Combine(Samples, "commands.yaml"), "--repo-root", root, "--out", In("d.json"));

            exit.ShouldBe(0);
            var text = File.ReadAllText(In("d.json"));
            text.ShouldNotContain(root);
            text.ShouldNotContain(root.Replace('\\', '/'));
            text.ShouldNotContain(root.Replace("\\", "\\\\"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // TC-D7
    [Fact]
    public async Task Two_runs_write_identical_bytes()
    {
        (await Run("--file", Kanban, "--out", In("a.json"))).Exit.ShouldBe(0);
        (await Run("--file", Kanban, "--out", In("b.json"))).Exit.ShouldBe(0);

        File.ReadAllBytes(In("a.json")).ShouldBe(File.ReadAllBytes(In("b.json")));
        File.ReadAllText(In("a.json")).ShouldBe(WorkflowExportTests.Export(Kanban));
    }

    // TC-D8
    [Fact]
    public async Task Broken_yaml_exits_1_with_violations_and_writes_nothing()
    {
        File.WriteAllText(In("bad.workflow.yaml"), "id: bad\nnot-a-key: 1\n");

        var (exit, stdout, stderr) = await Run("--file", In("bad.workflow.yaml"));

        exit.ShouldBe(1);
        stdout.ShouldBeEmpty();
        stderr.ShouldContain("problem(s) in " + In("bad.workflow.yaml") + ".");
        Files().ShouldBe(["bad.workflow.yaml"]);
    }

    // TC-D9
    [Fact]
    public async Task An_unknown_command_exits_1_and_leaves_an_existing_target_untouched()
    {
        File.WriteAllText(In("commands.yaml"), "commands:\n  other:\n    executable: {name: dotnet, args: [--version]}\n    timeout: 1m\n");
        File.WriteAllText(In("w.workflow.yaml"), """
            roles: [dev]
            types:
              story:
                initial: open
                states:
                  open:
                    actions:
                      go: {roles: dev, to: done, before: [missing-command]}
                  done: {}
            """);
        File.WriteAllText(In("w.workflow.json"), "keep");

        var (exit, _, stderr) = await Run("--file", In("w.workflow.yaml"), "--commands", In("commands.yaml"));

        exit.ShouldBe(1);
        stderr.ShouldContain("missing-command");
        File.ReadAllText(In("w.workflow.json")).ShouldBe("keep");
        Files().ShouldBe(["commands.yaml", "w.workflow.json", "w.workflow.yaml"]);
    }

    // TC-D10
    [Fact]
    public async Task Out_equal_to_file_is_refused_and_the_input_survives()
    {
        Minimal("flow.yaml");
        var bytes = File.ReadAllBytes(In("flow.yaml"));

        var same = await Run("--file", In("flow.yaml"), "--out", In("flow.yaml"));
        var relative = await Run("--file", In("flow.yaml"), "--out", In("sub", "..", "flow.yaml"));

        same.Exit.ShouldBe(1);
        same.Err.ShouldContain("refusing to overwrite");
        relative.Exit.ShouldBe(1);
        relative.Err.ShouldContain("refusing to overwrite");

        File.ReadAllBytes(In("flow.yaml")).ShouldBe(bytes);
    }

    [Fact]
    public async Task A_case_only_difference_is_the_same_path_only_where_the_file_system_ignores_case()
    {
        Minimal("flow.yaml");
        var bytes = File.ReadAllBytes(In("flow.yaml"));

        var (exit, _, stderr) = await Run("--file", In("flow.yaml"), "--out", In("Flow.yaml"));

        File.ReadAllBytes(In("flow.yaml")).ShouldBe(bytes);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            exit.ShouldBe(1);
            stderr.ShouldContain("refusing to overwrite");
        }
        else
        {
            exit.ShouldBe(0, stderr);
            Valid(File.ReadAllText(In("Flow.yaml"))).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task A_workflow_without_an_id_is_named_by_its_file_name_up_to_the_first_dot()
    {
        var (exit, _, stderr) = await Run("--file", Minimal("my.flow.yaml"), "--out", In("o.json"));

        exit.ShouldBe(0, stderr);
        JsonDocument.Parse(File.ReadAllText(In("o.json"))).RootElement.GetProperty("workflow").GetProperty("id").GetString().ShouldBe("my");
    }

    // TC-D11
    [Fact]
    public async Task A_missing_out_folder_exits_1_and_is_not_created()
    {
        var target = In("missing", "dir", "x.json");

        var (exit, _, stderr) = await Run("--file", Kanban, "--out", target);

        exit.ShouldBe(1);
        stderr.ShouldContain($"export-workflow: folder '{In("missing", "dir")}' does not exist.");
        Directory.Exists(In("missing")).ShouldBeFalse();
    }

    // TC-D12
    [Fact]
    public async Task A_target_held_open_fails_cleanly_and_leaves_no_temp_file()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows refuses to replace an open file; other systems let a rename replace it.");
        File.WriteAllText(In("k.json"), "keep");
        int exit;
        string stderr;
        using (new FileStream(In("k.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            (exit, _, stderr) = await Run("--file", Kanban, "--out", In("k.json"));
        }

        exit.ShouldBe(1);
        stderr.ShouldContain("export-workflow failed:");
        File.ReadAllText(In("k.json")).ShouldBe("keep");
        Files().ShouldBe(["k.json"]);
    }

    // TC-D13
    [Fact]
    public async Task Concurrent_exports_into_one_folder_keep_their_own_files()
    {
        File.WriteAllText(In("other.txt"), "x");

        var runs = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Run("--file", Kanban, "--out", In($"k{i}.json"))));

        runs.ShouldAllBe(r => r.Exit == 0);
        var expected = WorkflowExportTests.Export(Kanban);
        for (var i = 0; i < 6; i++)
        {
            File.ReadAllText(In($"k{i}.json")).ShouldBe(expected);
        }

        File.ReadAllText(In("other.txt")).ShouldBe("x");
        Files().Length.ShouldBe(7);
    }

    // TC-D14
    [Fact]
    public async Task No_file_argument_fails_with_usage()
    {
        var (exit, _, stderr) = await Run();

        exit.ShouldBe(1);
        stderr.ShouldContain(ExportWorkflowCommand.Usage);
    }

    [Fact]
    public async Task A_missing_input_file_fails()
    {
        var (exit, _, stderr) = await Run("--file", In("absent.yaml"));

        exit.ShouldBe(1);
        stderr.ShouldContain("not found");
    }

    [Fact]
    public async Task A_directory_as_file_fails()
    {
        var (exit, _, stderr) = await Run("--file", _dir);

        exit.ShouldBe(1);
        stderr.ShouldContain("not found");
    }

    [Fact]
    public async Task A_blank_out_fails()
    {
        var (exit, _, stderr) = await Run("--file", Kanban, "--out", " ");

        exit.ShouldBe(1);
        stderr.ShouldContain("--out");
        Files().ShouldBeEmpty();
    }

    [Fact]
    public async Task The_written_text_has_no_byte_order_mark_and_no_carriage_return()
    {
        (await Run("--file", Kanban, "--out", In("k.json"))).Exit.ShouldBe(0);

        var bytes = File.ReadAllBytes(In("k.json"));
        bytes.Take(3).ShouldNotBe(Encoding.UTF8.GetPreamble());
        bytes.ShouldNotContain((byte)'\r');
    }
}
