using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Cli;
using AgentWorkflow.Mcp.Composition;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

// diagram: renders a workflow file to Mermaid like the server's get_workflow_diagram, with no vault or token config.
public sealed class DiagramCommandTests
{
    private static readonly string Samples = Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples");
    private static readonly string Reviewed = Path.Combine(Samples, "default.workflow.yaml");
    private static readonly string Catalog = Path.Combine(Samples, "commands.yaml");

    [Theory]
    [InlineData(new[] { "diagram" }, true)]
    [InlineData(new[] { "validate-workflow" }, false)]
    [InlineData(new string[] { }, false)]
    public void Matches_only_the_diagram_verb(string[] args, bool expected) =>
        DiagramCommand.Matches(args).ShouldBe(expected);

    [Fact]
    public void Options_strips_the_leading_verb() =>
        DiagramCommand.Options(["diagram", "--file", "x.yaml"]).ShouldBe(["--file", "x.yaml"]);

    [Fact]
    public async Task Default_is_one_summary_diagram_with_a_group_per_type()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await DiagramCommand.RunAsync(() => Build(["--file", Reviewed, "--commands", Catalog, "--repo-root", Samples]), stdout, stderr);

        exit.ShouldBe(0);
        stderr.ToString().ShouldBeEmpty();
        var text = stdout.ToString();
        text.Split("```mermaid").Length.ShouldBe(2);
        text.ShouldContain("state \"task\" as task {");
        text.ShouldContain("approved [");
        text.ShouldNotContain("note right of");
    }

    [Fact]
    public async Task Split_layout_with_full_detail_prints_one_block_per_type_with_every_rule()
    {
        var stdout = new StringWriter();

        var exit = await DiagramCommand.RunAsync(() => Build(["--file", Reviewed, "--commands", Catalog, "--repo-root", Samples, "--layout", "split", "--detail", "full"]), stdout, new StringWriter());

        exit.ShouldBe(0);
        var text = stdout.ToString();
        text.Split("```mermaid").Length.ShouldBeGreaterThan(2);
        text.ShouldContain("lease-take");
    }

    [Fact]
    public async Task Unknown_detail_fails()
    {
        var stderr = new StringWriter();

        var exit = await DiagramCommand.RunAsync(() => Build(["--file", Reviewed, "--detail", "wide"]), new StringWriter(), stderr);

        exit.ShouldBe(1);
        stderr.ToString().ShouldContain("--detail must be summary or full");
    }

    [Fact]
    public async Task Type_filter_prints_only_that_type()
    {
        var stdout = new StringWriter();

        var exit = await DiagramCommand.RunAsync(() => Build(["--file", Reviewed, "--commands", Catalog, "--repo-root", Samples, "--type", "task"]), stdout, new StringWriter());

        exit.ShouldBe(0);
        stdout.ToString().ShouldContain("as task {");
        stdout.ToString().ShouldNotContain("as story {");
    }

    [Fact]
    public async Task Unknown_type_fails_and_lists_the_types()
    {
        var stderr = new StringWriter();

        var exit = await DiagramCommand.RunAsync(() => Build(["--file", Reviewed, "--commands", Catalog, "--repo-root", Samples, "--type", "nope"]), new StringWriter(), stderr);

        exit.ShouldBe(1);
        stderr.ToString().ShouldContain("no type 'nope'");
        stderr.ToString().ShouldContain("task");
    }

    [Fact]
    public async Task Missing_file_argument_fails_with_usage()
    {
        var stderr = new StringWriter();

        var exit = await DiagramCommand.RunAsync(() => Build([]), new StringWriter(), stderr);

        exit.ShouldBe(1);
        stderr.ToString().ShouldContain(DiagramCommand.Usage);
    }

    [Fact]
    public async Task Unreadable_file_fails()
    {
        var stderr = new StringWriter();

        var exit = await DiagramCommand.RunAsync(() => Build(["--file", Path.Combine(Samples, "absent.yaml")]), new StringWriter(), stderr);

        exit.ShouldBe(1);
        stderr.ToString().ShouldContain("not found");
    }

    [Fact]
    public async Task Invalid_definition_prints_its_violations_and_no_diagram()
    {
        var file = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.workflow.yaml");
        await File.WriteAllTextAsync(file, "id: bad\nnot-a-key: 1\n", TestContext.Current.CancellationToken);
        try
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();

            var exit = await DiagramCommand.RunAsync(() => Build(["--file", file]), stdout, stderr);

            exit.ShouldBe(1);
            stdout.ToString().ShouldBeEmpty();
            stderr.ToString().ShouldContain("problem(s)");
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static Microsoft.Extensions.Hosting.IHost Build(string[] args) => ValidateHost.CreateBuilder(args).Build();
}
