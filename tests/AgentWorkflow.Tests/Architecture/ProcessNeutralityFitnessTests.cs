using System.Text.RegularExpressions;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Application.Flows;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Process rules live in the definition: the engine and its hosts name no sample type, state, trigger or role.
public partial class ProcessNeutralityFitnessTests
{
    // Sample type, state, trigger and role names come from the loaded sample
    // workflow; the engine owns only the words in EngineReserved. A literal equal to a sample name that is not reserved is process data in code.
    // Engine-owned words that a sample workflow also uses as a name:
    //   system   the internal actor/role of engine-fired actions (routes, effects)
    //   claim, release, ask, answer   the triggers the engine itself defines
    //   resolved the submit field of the dispatch contract
    //   flag     a field/facet kind keyword, like text and number
    //   create, submit   the engine's own tool names and the trigger of a filed item
    //   @new     the pseudo-state an item is in before it exists
    private static readonly string[] EngineReserved = ["system", "claim", "release", "ask", "answer", "resolved", "flag", "create", "submit", "@new"];

    // A literal that merely equals a sample name and is not process data.
    private static readonly (string File, string Value, string Why)[] EngineAllowed =
    [
        ("ObsidianCliRunner.cs", "cancelled", "failure text for a cancelled CLI call"),
        ("AcpTypes.g.cs", "cancelled", "generated ACP protocol enum value"),
        ("DashboardCommand.cs", "open", "the --open flag name"),
        ("DashboardCommand.cs", "human", "documented default of --role; the flag overrides it"),
        ("ProductYamlLoader.cs", "review", "the output.review key of the workflow format"),
    ];

    [Theory]
    [InlineData("AgentWorkflow.Core")]
    [InlineData("AgentWorkflow.Stores")]
    [InlineData("AgentWorkflow.Application")]
    [InlineData("AgentWorkflow.Composition")]
    [InlineData("AgentWorkflow.Mcp")]
    [InlineData("AgentWorkflow.Cli")]
    public void Engine_source_names_no_sample_process_value(string project)
    {
        var def = EngineWorld.Load(Path.Combine(TestFixtures.Dir, "server-engine.yaml")).Value!;
        var sample = def.Initials.Keys
            .Concat(def.Initials.Values)
            .Concat(def.Actions.Select(a => a.From))
            .Concat(def.Terminal!.Values.SelectMany(t => t))
            .Concat(def.Actions.Select(a => a.On.Name))
            .Concat(def.Actions.SelectMany(a => a.Roles))
            .Except(EngineReserved)
            .ToHashSet(StringComparer.Ordinal);
        sample.ShouldContain("story");
        sample.ShouldContain("done");

        var files = SourceTree.CSharpFiles(project).ToList();
        files.ShouldNotBeEmpty();
        files.SelectMany(f => StringLiteral().Matches(File.ReadAllText(f)).Where(m => m.Groups[1].Success).Select(m => (File: Path.GetFileName(f), m.Groups[1].Value)))
            .Where(x => sample.Contains(x.Value) && !EngineAllowed.Any(a => a.File == x.File && a.Value == x.Value))
            .Select(x => $"{x.File}: \"{x.Value}\"")
            .ShouldBeEmpty();
    }

    // Comments and char literals are consumed first so a quote inside them cannot shift the pairing of string literals.
    [GeneratedRegex(""""//[^\n]*|'(?:\\.|[^'\\\n])'|"((?:\\.|[^"\\\n])*)"""")]
    private static partial Regex StringLiteral();
}
