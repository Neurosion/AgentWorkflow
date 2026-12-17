using System.Text.RegularExpressions;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Stores are timed by one decorator composition adds (TracedStore, plus TracedObsidianRunner for Obsidian evals); no store, and
// nothing in Core, names a telemetry library.
public partial class StoreTelemetryFitnessTests
{
    [GeneratedRegex(@"\bMeter\b|\bActivitySource\b|System\.Diagnostics\.Metrics|\bStartActivity\b|\bActivity\.Current\b|\bHistogram<|\bCounter<")]
    private static partial Regex TelemetryLibrary();

    [GeneratedRegex(@"//[^\n]*")]
    private static partial Regex LineComment();

    private static IEnumerable<string> Naming(string project) =>
        SourceTree.CSharpFiles(project)
            .Where(f => TelemetryLibrary().IsMatch(LineComment().Replace(File.ReadAllText(f), "")))
            .Select(f => Path.GetRelativePath(SourceTree.Root, f));

    [Theory]
    [InlineData("AgentWorkflow.Stores")]
    [InlineData("AgentWorkflow.Core")]
    public void Names_no_telemetry_library(string project) =>
        Naming(project).ShouldBeEmpty();

    [Fact]
    public async Task The_composed_store_is_timed_inside_the_retry()
    {
        await using var server = await TestServer.StartAsync("dev");

        var world = server.Services.GetRequiredService<EngineWorld>();

        world.Store.ShouldBeOfType<ResilientStore>().Inner.ShouldBeAssignableTo<TracedStore>()!.Inner.ShouldBeOfType<FileStateStore>();
    }

    // Every store kind StoreModules opens passes through the one wrap; the Obsidian arm also times each eval.
    [Fact]
    public void Composition_wraps_every_opened_store_and_the_obsidian_runner()
    {
        var composition = File.ReadAllText(Path.Combine(SourceTree.ProjectDir("AgentWorkflow.Composition"), "EngineComposition.cs"));
        var modules = File.ReadAllText(Path.Combine(SourceTree.ProjectDir("AgentWorkflow.Composition"), "StoreModules.cs"));

        composition.ShouldContain("var (opened, _, defaultPlans) = StoreModules.Open(config);");
        composition.ShouldContain("ResilientStore.Wrap(TracedStore.Wrap(opened, storeLog), retry)");
        composition.ShouldContain("new TracedPlanLog(");
        modules.ShouldContain("new TracedObsidianRunner(runner)");
        modules.ShouldContain("CallTelemetry.GateWaited");
    }
}
