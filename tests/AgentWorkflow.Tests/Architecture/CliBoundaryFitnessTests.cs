using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// The aw command and the MCP server are separate executables: the Cli starts the server, it never is the server.
public partial class CliBoundaryFitnessTests
{
    private const string Cli = "AgentWorkflow.Cli";
    private const string Mcp = "AgentWorkflow.Mcp";

    [GeneratedRegex(@"\bEnvironment\.ProcessPath\b")]
    private static partial Regex OwnProcessPath();

    [GeneratedRegex(@"using AgentWorkflow\.Mcp\b|AgentWorkflow\.Mcp\.")]
    private static partial Regex McpTypeUse();

    [GeneratedRegex(@"\bServerHost\b|\bAddMcpServer\b|\bMcpServerTool\w*\b|\bModelContextProtocol\.Server\b")]
    private static partial Regex ServerSurface();

    // Any read of the command line other than handing it whole to the host builder: indexing, list patterns, switch, foreach, LINQ over it.
    [GeneratedRegex(@"\bargs\s*\[|\bargs\s+is\s*[\[\(]|\bargs\s+switch\b|\bin\s+args\b|\bargs\s*\.\s*(First|Last|Skip|Take|Any|All|Contains|Length|Count|ElementAt|Select|Where)|\bGetCommandLineArgs")]
    private static partial Regex ArgumentInspection();

    // Guards the regex itself: its leading word boundary was once lost to backspace characters, so the match no longer anchored on the name args.
    [Theory]
    [InlineData("var first = args[0];", true)]
    [InlineData("if (args is [\"hook\", ..])", true)]
    [InlineData("foreach (var a in args)", true)]
    [InlineData("return args switch { _ => 1 };", true)]
    [InlineData("args.Length > 0", true)]
    [InlineData("args.Any()", true)]
    [InlineData("Environment.GetCommandLineArgs()", true)]
    [InlineData("var x = other.Args.First();", false)]
    [InlineData("var y = myargs[0];", false)]
    [InlineData("var z = x.Args;", false)]
    [InlineData("foreach (var a in myargs)", false)]
    [InlineData("var b = Builder.CreateBuilder(args);", false)]
    [InlineData("var c = Parse(args).Build();", false)]
    public void The_argument_inspection_pattern_matches_reads_of_args_and_nothing_else(string code, bool expected) =>
        ArgumentInspection().IsMatch(code).ShouldBe(expected);

    [Fact]
    public void The_cli_never_launches_itself_as_the_server() =>
        SourceTree.CSharpFiles(Cli).Where(f => OwnProcessPath().IsMatch(File.ReadAllText(f))).Select(f => Path.GetRelativePath(SourceTree.Root, f)).ShouldBeEmpty();

    [Fact]
    public void The_cli_names_no_mcp_project_type() =>
        SourceTree.CSharpFiles(Cli).Where(f => McpTypeUse().IsMatch(File.ReadAllText(f))).Select(f => Path.GetRelativePath(SourceTree.Root, f)).ShouldBeEmpty();

    [Fact]
    public void The_cli_hosts_no_mcp_server() =>
        SourceTree.CSharpFiles(Cli).Where(f => ServerSurface().IsMatch(File.ReadAllText(f))).Select(f => Path.GetRelativePath(SourceTree.Root, f)).ShouldBeEmpty();

    // The verbs run the tools in process, so the Cli has no MCP SDK at all.
    [Fact]
    public void The_cli_references_no_mcp_package_or_project_and_names_no_sdk_type()
    {
        var project = File.ReadAllText(Path.Combine(SourceTree.ProjectDir(Cli), $"{Cli}.csproj"));
        project.ShouldNotContain("ModelContextProtocol");
        project.ShouldNotContain($"{Mcp}.csproj");
        SourceTree.CSharpFiles(Cli).Where(f => File.ReadAllText(f).Contains("ModelContextProtocol", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(SourceTree.Root, f)).ShouldBeEmpty();
    }

    [Fact]
    public void The_mcp_project_names_no_cli_namespace_and_dispatches_no_command()
    {
        // ServerArguments only prints the package a user who typed `aw <command>` at the server should run instead; it references no Cli type.
        SourceTree.CSharpFiles(Mcp).Where(f => Path.GetFileName(f) != "ServerArguments.cs")
            .Where(f => File.ReadAllText(f).Contains("AgentWorkflow.Cli", StringComparison.Ordinal)).ShouldBeEmpty();
        // ServerArguments reads the command line only to reject a bare command word; it runs none.
        SourceTree.CSharpFiles(Mcp).Where(f => Path.GetFileName(f) != "ServerArguments.cs").Where(f => ArgumentInspection().IsMatch(File.ReadAllText(f))).Select(f => Path.GetRelativePath(SourceTree.Root, f)).ShouldBeEmpty();
        File.ReadAllText(Path.Combine(SourceTree.ProjectDir(Mcp), $"{Mcp}.csproj")).ShouldNotContain($"{Cli}.csproj");
    }
}
