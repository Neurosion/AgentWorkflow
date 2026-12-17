using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Obsidian is one store among several: nothing outside its adapter names it, and stores never reach into each other.
public partial class StoreIsolationFitnessTests
{
    [GeneratedRegex(@"\bobsidian\b|\bvault\b", RegexOptions.IgnoreCase)]
    private static partial Regex StoreTerm();

    private static IEnumerable<string> Files(string project, string? folder = null) =>
        SourceTree.CSharpFiles(project).Where(f => folder is null || Path.GetRelativePath(SourceTree.ProjectDir(project), f).StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal));

    private static IEnumerable<string> Matching(IEnumerable<string> files, Regex pattern) =>
        files.Where(f => pattern.IsMatch(File.ReadAllText(f))).Select(f => Path.GetRelativePath(SourceTree.Root, f));

    [Theory]
    [InlineData("AgentWorkflow.Core")]
    [InlineData("AgentWorkflow.Application")]
    public void Core_layers_do_not_name_a_store(string project) =>
        Matching(Files(project), StoreTerm()).ShouldBeEmpty();

    [Fact]
    public void Mcp_names_no_store() =>
        Matching(Files("AgentWorkflow.Mcp"), StoreTerm()).ShouldBeEmpty();

    // The commands at the project root (setup writes store settings) and the hosts may name a store as text; the rest of the Cli may not.
    [Fact]
    public void Cli_names_a_store_only_in_its_hosts_and_commands()
    {
        // Env-var and key names the run loop refuses to hand an agent; text only, no store dependency.
        var textOnly = new[] { "AgentSessionFactory.cs" };
        var cli = SourceTree.ProjectDir("AgentWorkflow.Cli");
        Matching(Files("AgentWorkflow.Cli"), StoreTerm())
            .Where(f => Path.GetRelativePath(cli, Path.Combine(SourceTree.Root, f)) is var relative
                && relative.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !relative.StartsWith("Hosting" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Where(f => !textOnly.Contains(Path.GetFileName(f)))
            .ShouldBeEmpty();
    }

    // ---- Core and Stores ----
    // Comments may mention a store (a comment is not a dependency); code may not.
    [GeneratedRegex(@"//[^\n]*")]
    private static partial Regex LineComment();

    private static IEnumerable<string> CodeMatching(IEnumerable<string> files, Regex pattern) =>
        files.Where(f => pattern.IsMatch(LineComment().Replace(File.ReadAllText(f), ""))).Select(f => Path.GetRelativePath(SourceTree.Root, f));

    [Fact]
    public void Core_does_not_name_a_store() =>
        CodeMatching(Files("AgentWorkflow.Core"), StoreTerm()).ShouldBeEmpty();

    [Fact]
    public void Core_does_not_name_the_Stores_assembly() =>
        CodeMatching(Files("AgentWorkflow.Core"), new Regex(@"AgentWorkflow\.Stores\b|\bFileStateStore\b|\bObsidianStore\b")).ShouldBeEmpty();

    [Fact]
    public void The_file_store_does_not_reference_the_obsidian_store() =>
        CodeMatching(Files("AgentWorkflow.Stores", "FileSystem"), new Regex(@"Stores\.Obsidian|\bObsidian\w*")).ShouldBeEmpty();

    [Fact]
    public void The_obsidian_store_does_not_reference_the_file_store() =>
        CodeMatching(Files("AgentWorkflow.Stores", "Obsidian"), new Regex(@"Stores\.FileSystem|\b(FileStateStore|FilePlanLog|FileItemCodec|JsonListCodec)\b")).ShouldBeEmpty();

    // The scans above are non-vacuous: both store folders exist and hold code.
    [Theory]
    [InlineData("FileSystem", 3)]
    [InlineData("Obsidian", 9)]
    public void The_store_folders_hold_the_code_the_isolation_rules_scan(string folder, int atLeast) =>
        Files("AgentWorkflow.Stores", folder).Count().ShouldBeGreaterThanOrEqualTo(atLeast);
}
