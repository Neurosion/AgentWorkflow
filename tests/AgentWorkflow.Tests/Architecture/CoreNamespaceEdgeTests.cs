using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// The compiler cannot enforce edges between folders of one project, so Core's inner layering is checked on source:
// every `AgentWorkflow.Core.<Layer>` namespace named in a file must be the file's own layer or an allowed dependency.
// The text scan misses relative references (`Contracts.X` inside `namespace AgentWorkflow.Core.Planning` binds to the sibling
// namespace with no `using`), so a Roslyn pass resolves every name in the source and checks the namespace its symbol lives in.
public partial class CoreNamespaceEdgeTests
{
    private const string Core = "AgentWorkflow.Core";

    // Layer -> layers it may use. Contracts uses nothing.
    internal static readonly IReadOnlyDictionary<string, string[]> Edges = new Dictionary<string, string[]>
    {
        ["Contracts"] = [],
        ["Planning"] = ["Contracts"],
        ["Commands"] = ["Contracts", "Planning"],
        ["Definitions"] = ["Contracts", "Planning", "Commands"],
    };

    [Fact]
    public void Core_layers_use_only_allowed_layers()
    {
        var violations = SourceTree.CSharpFiles(Core)
            .SelectMany(f => Violations(f, File.ReadAllText(f)))
            .ToList();

        violations.ShouldBeEmpty();
    }

    [Fact]
    public void Core_files_declare_the_namespace_of_their_folder()
    {
        var wrong = SourceTree.CSharpFiles(Core)
            .Select(f => (File: f, Layer: LayerOf(f)))
            .Where(x => x.Layer is not null)
            .Where(x => !Regex.IsMatch(
                File.ReadAllText(x.File),
                $@"^\s*namespace\s+{Regex.Escape(Core)}\.{x.Layer}\b",
                RegexOptions.Multiline,
                TimeSpan.FromSeconds(2)))
            .Select(x => x.File)
            .ToList();

        wrong.ShouldBeEmpty();
    }

    [Fact]
    public void Core_names_resolve_only_into_allowed_layers()
    {
        var edges = ResolvedEdges();

        // The pass must see real cross-layer use, else a broken compilation would make it vacuous.
        edges.ShouldContain(e => e.Layer == "Planning" && e.Used == "Contracts");
        edges.ShouldContain(e => e.Layer == "Definitions" && e.Used == "Commands");

        edges.Where(e => e.Used != e.Layer && !Edges[e.Layer].Contains(e.Used))
            .Select(e => $"{e.File}:{e.Line}: {e.Layer} must not use {e.Used} ({e.Symbol})")
            .Distinct()
            .ShouldBeEmpty();
    }

    // Every resolved simple name in Core's source, with the Core layer its symbol is declared in.
    private static List<(string File, int Line, string Layer, string Used, string Symbol)> ResolvedEdges()
    {
        var files = SourceTree.CSharpFiles(Core).ToList();
        var trees = files
            .Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), path: f))
            .Append(CSharpSyntaxTree.ParseText(ImplicitUsings))
            .ToList();
        // The built Core assembly is on the trusted list too; leave it out so the source declares each type once.
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path => Path.GetFileNameWithoutExtension(path) != Core)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create(
            "CoreEdgeScan",
            trees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var found = new List<(string, int, string, string, string)>();
        foreach (var tree in trees.Where(t => t.FilePath.Length > 0))
        {
            var layer = LayerOf(tree.FilePath)!;
            var model = compilation.GetSemanticModel(tree);
            foreach (var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
            {
                var info = model.GetSymbolInfo(name);
                var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
                if (symbol is null or INamespaceSymbol) continue;
                var ns = symbol.ContainingNamespace?.ToDisplayString() ?? "";
                var m = NamespaceUse().Match(ns);
                if (m.Success)
                {
                    found.Add((tree.FilePath, name.GetLocation().GetLineSpan().StartLinePosition.Line + 1, layer, m.Groups[1].Value, symbol.ToDisplayString()));
                }
            }
        }

        return found;
    }

    // What `<ImplicitUsings>enable</ImplicitUsings>` adds for Microsoft.NET.Sdk.
    private const string ImplicitUsings =
        "global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; " +
        "global using System.Net.Http; global using System.Threading; global using System.Threading.Tasks;";

    [Theory]
    [InlineData("Contracts", "using AgentWorkflow.Core.Planning;", 1)]
    [InlineData("Contracts", "using AgentWorkflow.Core.Contracts;", 0)]
    [InlineData("Planning", "using AgentWorkflow.Core.Contracts;", 0)]
    [InlineData("Planning", "using AgentWorkflow.Core.Commands;", 1)]
    [InlineData("Commands", "using AgentWorkflow.Core.Planning;", 0)]
    [InlineData("Commands", "using AgentWorkflow.Core.Definitions;", 1)]
    [InlineData("Definitions", "var x = AgentWorkflow.Core.Commands.BuiltIns.All;", 0)]
    [InlineData("Definitions", "using AgentWorkflow.Core.Elsewhere;", 1)]
    [InlineData("Definitions", "using static AgentWorkflow.Core.Commands.OutputValues;", 0)]
    public void Edge_check_flags_disallowed_layers(string layer, string line, int expected)
    {
        UsedLayers(line).Count(l => l != layer && !Edges[layer].Contains(l)).ShouldBe(expected);
    }

    private static IEnumerable<string> Violations(string file, string text)
    {
        var layer = LayerOf(file);
        if (layer is null || !Edges.TryGetValue(layer, out var allowed))
        {
            yield return $"{file}: not under a known Core folder ({string.Join(", ", Edges.Keys)})";
            yield break;
        }

        foreach (var used in UsedLayers(text).Distinct())
        {
            if (used != layer && !allowed.Contains(used))
            {
                yield return $"{file}: {layer} must not use {used}";
            }
        }
    }

    private static IEnumerable<string> UsedLayers(string text) =>
        NamespaceUse().Matches(text).Select(m => m.Groups[1].Value);

    private static string? LayerOf(string file) =>
        Path.GetRelativePath(SourceTree.ProjectDir(Core), file)
            .Split(Path.DirectorySeparatorChar) is [var first, _, ..] ? first : null;

    [GeneratedRegex(@"\bAgentWorkflow\.Core\.(\w+)", RegexOptions.None, 2000)]
    private static partial Regex NamespaceUse();
}
