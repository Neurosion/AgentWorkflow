using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Unexpected failures are reported in one place: tools and use cases let exceptions propagate to ToolCalls.
public partial class FailureReportingFitnessTests
{
    private static readonly string[] All =
        ["AgentWorkflow.Application", "AgentWorkflow.Composition", "AgentWorkflow.Mcp", "AgentWorkflow.Cli"];

    [GeneratedRegex(@"\bInternalError\b|\.Internal\(|""internal-error""")]
    private static partial Regex InternalErrorUse();

    [GeneratedRegex(@"\bcatch\b")]
    private static partial Regex Catch();

    private static IEnumerable<(string Path, string Text)> Sources() =>
        All.SelectMany(SourceTree.CSharpFiles)
            .Select(f => (Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/'), File.ReadAllText(f)));

    [Fact]
    public void The_internal_error_code_is_used_only_by_ToolReply_and_ToolCalls() =>
        Sources().Where(s => InternalErrorUse().IsMatch(s.Text)).Select(s => s.Path).Order()
            .ShouldBe(["src/AgentWorkflow.Application/Tools/ToolReply.cs", "src/AgentWorkflow.Composition/ToolCalls.cs"]);

    // The tool classes sit in folders under Tools/; the files directly in it are the shared call plumbing.
    private static bool IsToolClass(string path) =>
        path.StartsWith("src/AgentWorkflow.Application/Tools/", StringComparison.Ordinal)
        && path["src/AgentWorkflow.Application/Tools/".Length..].Contains('/');

    [Fact]
    public void Tool_methods_and_use_cases_do_not_catch() =>
        Sources()
            .Where(s => IsToolClass(s.Path) && Catch().IsMatch(s.Text))
            .Select(s => s.Path)
            .ShouldBeEmpty();

    // Core + Stores. Catching is allowed only where an adapter meets the outside world or turns a parse/timeout failure into a Violation.
    // Anything else (Core/Planning: the engine and its use cases) lets exceptions propagate to ToolCalls.
    private static readonly string[] EngineProjects = ["AgentWorkflow.Core", "AgentWorkflow.Stores"];

    private static readonly (string Prefix, string Why)[] CatchExempt =
    [
        ("src/AgentWorkflow.Stores/", "store adapters: file IO races, JSON/YAML decode errors and the Obsidian CLI process become Violations"),
        ("src/AgentWorkflow.Core/Commands/", "command runner: child process start/cancel, catalog parsing and the registry deadline"),
        ("src/AgentWorkflow.Core/Definitions/", "definition loaders: YAML/JSON load exceptions become load Violations"),
        ("src/AgentWorkflow.Core/Contracts/Constraints.cs", "regex predicate: bad pattern or timeout becomes a Violation"),
        ("src/AgentWorkflow.Core/Contracts/YamlTree.cs", "YAML parse error becomes YamlLoadException"),
    ];

    private static IEnumerable<(string Path, string Text)> EngineSources() =>
        EngineProjects.SelectMany(SourceTree.CSharpFiles)
            .Select(f => (Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/'), File.ReadAllText(f)));

    [Fact]
    public void Core_and_Stores_never_name_the_internal_error_code() =>
        EngineSources().Where(s => InternalErrorUse().IsMatch(s.Text)).Select(s => s.Path).ShouldBeEmpty();

    [Fact]
    public void Core_catches_only_in_the_exempt_adapter_folders() =>
        EngineSources()
            .Where(s => Catch().IsMatch(s.Text) && !CatchExempt.Any(e => s.Path.StartsWith(e.Prefix, StringComparison.Ordinal)))
            .Select(s => s.Path)
            .ShouldBeEmpty();

    // An exemption nobody uses is a hole that stays open; every entry must still cover a catch.
    [Fact]
    public void Every_catch_exemption_covers_a_catch()
    {
        foreach (var (prefix, why) in CatchExempt)
        {
            EngineSources().Any(s => s.Path.StartsWith(prefix, StringComparison.Ordinal) && Catch().IsMatch(s.Text))
                .ShouldBeTrue($"no catch under {prefix} ({why})");
        }
    }

    [Fact]
    public void The_engine_planner_has_no_catch_and_the_scan_sees_it()
    {
        var planning = EngineSources().Where(s => s.Path.StartsWith("src/AgentWorkflow.Core/Planning/", StringComparison.Ordinal)).ToList();

        planning.ShouldContain(s => s.Path.EndsWith("/Engine.cs", StringComparison.Ordinal));
        planning.Where(s => Catch().IsMatch(s.Text)).ShouldBeEmpty();
    }
}
