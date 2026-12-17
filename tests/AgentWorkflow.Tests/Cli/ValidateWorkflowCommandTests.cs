using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Cli;
using AgentWorkflow.Mcp.Composition;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

// validate-workflow: loads a definition like the server and reports every violation, with no vault or token config.
public sealed class ValidateWorkflowCommandTests
{
    private static readonly string Samples = Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples");

    [Theory]
    [InlineData(new[] { "validate-workflow" }, true)]
    [InlineData(new[] { "mint-token" }, false)]
    [InlineData(new string[] { }, false)]
    public void Matches_only_the_validate_workflow_verb(string[] args, bool expected) =>
        ValidateWorkflowCommand.Matches(args).ShouldBe(expected);

    [Fact]
    public void Options_strips_the_leading_verb() =>
        ValidateWorkflowCommand.Options(["validate-workflow", "--file", "x.yaml"]).ShouldBe(["--file", "x.yaml"]);

    [Fact]
    public async Task Valid_definition_prints_ok()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var file = Path.Combine(Samples, "features", "01-minimal.workflow.yaml");

        var exit = await ValidateWorkflowCommand.RunAsync(() => Build(["--file", file]), stdout, stderr);

        exit.ShouldBe(0);
        stdout.ToString().ShouldStartWith("OK");
        stderr.ToString().ShouldBeEmpty();
    }

    [Fact]
    public async Task Invalid_definition_prints_every_violation_with_its_path()
    {
        var file = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.workflow.yaml");
        await File.WriteAllTextAsync(file, "id: bad\nnot-a-key: 1\n", TestContext.Current.CancellationToken);
        try
        {
            var stderr = new StringWriter();

            var exit = await ValidateWorkflowCommand.RunAsync(() => Build(["--file", file]), new StringWriter(), stderr);

            exit.ShouldBe(1);
            stderr.ToString().ShouldContain("violation(s)");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Commands_using_repo_and_worktree_validate_with_a_repo_root()
    {
        var file = Path.Combine(Samples, "features", "18-commands.workflow.yaml");
        var catalog = Path.Combine(Samples, "commands.yaml");

        var ok = await ValidateWorkflowCommand.RunAsync(() => Build(["--file", file, "--commands", catalog, "--repo-root", Samples]), new StringWriter(), new StringWriter());

        ok.ShouldBe(0);
    }

    [Fact]
    public async Task Real_error_with_lint_hits_fails()
    {
        using var fixture = new Fixture("""{"type": "object", "additionalProperties": false, "properties": {"a": {"type": "integer"}}}""");
        var stderr = new StringWriter();

        var exit = await ValidateWorkflowCommand.RunAsync(() => Build(["--file", fixture.Workflow("{schema: out.json}", to: "nowhere")]), new StringWriter(), stderr);

        exit.ShouldBe(1);
        stderr.ToString().ShouldContain("nowhere");
        stderr.ToString().ShouldContain("violation(s)");
    }

    [Fact]
    public async Task Clean_definition_prints_no_warning()
    {
        using var fixture = new Fixture("""{"type": "object", "additionalProperties": false, "properties": {"a": {"description": "d", "type": "string", "maxLength": 9}}}""");
        var stdout = new StringWriter();

        var exit = await ValidateWorkflowCommand.RunAsync(() => Build(["--file", fixture.Workflow("{schema: out.json}")]), stdout, new StringWriter());

        exit.ShouldBe(0);
        Lines(stdout).ShouldBe([$"OK {fixture.Path}"]);
    }

    [Theory]
    [InlineData("obsidian", true)]
    [InlineData("filesystem", false)]
    public async Task An_object_part_with_no_render_hint_warns_only_for_the_obsidian_store(string kind, bool warns)
    {
        using var fixture = new Fixture("""{"type": "object", "additionalProperties": false, "properties": {"a": {"description": "d", "type": "string", "maxLength": 9}}}""");
        var file = fixture.Workflow("{schema: out.json}", parts: "parts:\n  review: {type: object}\n");
        var stdout = new StringWriter();

        var exit = await ValidateWorkflowCommand.RunAsync(() => Build(["--file", file, "--Store:Kind", kind]), stdout, new StringWriter());

        exit.ShouldBe(0);
        stdout.ToString().Contains("part-unhinted").ShouldBe(warns);
    }

    [Fact]
    public async Task Missing_file_argument_fails()
    {
        var stderr = new StringWriter();

        var exit = await ValidateWorkflowCommand.RunAsync(() => Build([]), new StringWriter(), stderr);

        exit.ShouldBe(1);
        stderr.ToString().ShouldContain("--file");
    }

    [Fact]
    public async Task Unknown_file_fails()
    {
        var stderr = new StringWriter();

        var exit = await ValidateWorkflowCommand.RunAsync(() => Build(["--file", "nope.yaml"]), new StringWriter(), stderr);

        exit.ShouldBe(1);
        stderr.ToString().ShouldContain("not found");
    }

    private static Microsoft.Extensions.Hosting.IHost Build(string[] args) => ValidateHost.CreateBuilder(args).Build();

    private static string[] Lines(StringWriter writer) => writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    // A definitions folder holding out.json and one workflow whose `finish` output is given.
    private sealed class Fixture : IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("agentworkflow-").FullName;

        public Fixture(string schema) => File.WriteAllText(System.IO.Path.Combine(_dir, "out.json"), schema);

        public string Path => System.IO.Path.Combine(_dir, "lint.workflow.yaml");

        public string Workflow(string finish, string to = "done", string parts = "")
        {
            File.WriteAllText(Path, parts + $$"""
                roles: [dev, human]
                types:
                  story:
                    initial: open
                    states:
                      open:
                        actions:
                          claim: {roles: dev, lease: PT1H}
                          finish: {roles: dev, to: {{to}}, output: {{finish}}, if: {lease-claimed-by: true}, do: [lease-release]}
                      done: {}
                """);
            return Path;
        }

        public void Dispose() => Directory.Delete(_dir, recursive: true);
    }
}
