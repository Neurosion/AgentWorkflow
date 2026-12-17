using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Cli;

// The workflows `setup` can write, read from the embedded catalog (presets.yaml): name -> description, workflow file and command catalog.
// The first catalog entry is the one written when none is named. Nothing here names a preset, type, state or role.
internal static partial class Presets
{
    private const string CatalogFile = "presets.yaml";
    private const string CommandsFile = "commands.yaml";
    private const int TimeoutMs = 1000;

    internal sealed record Preset(string Name, string Description, string Workflow, string Commands);

    // One file setup would write: the full path and its content.
    internal sealed record Target(string Path, string Content);

    [GeneratedRegex(@"\bschema:\s*[""']?(?<p>[^\s""'#}]+\.json)", RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex SchemaRef();

    public static IReadOnlyList<Preset> Catalog(ISetupAssets assets)
    {
        if (!assets.Presets.TryGetValue(CatalogFile, out var text))
        {
            return [];
        }

        var stream = new YamlStream();
        stream.Load(new StringReader(text));
        var result = new List<Preset>();
        if (stream.Documents.Count > 0 && stream.Documents[0].RootNode is YamlMappingNode root)
        {
            foreach (var (key, value) in root.Children)
            {
                if (key is YamlScalarNode { Value: { } name } && value is YamlMappingNode entry)
                {
                    result.Add(new Preset(name, Scalar(entry, "description"), Scalar(entry, "workflow"), Scalar(entry, "commands")));
                }
            }
        }

        return result;
    }

    // Exact, case-sensitive match against the catalog: the name is never used as a path.
    public static Preset? Find(IReadOnlyList<Preset> catalog, string name) => catalog.FirstOrDefault(p => p.Name == name);

    public static IEnumerable<string> Lines(IReadOnlyList<Preset> catalog) => catalog.Select(p => $"  {p.Name}: {p.Description}");

    // The workflow plus every schema file it references, placed where the loader will look: relative to the workflow file.
    public static IReadOnlyList<Target> Targets(ISetupAssets assets, Preset preset, string workflowPath)
    {
        var text = assets.Presets[preset.Workflow];
        var dir = Path.GetDirectoryName(workflowPath)!;
        var targets = new List<Target> { new(workflowPath, text) };
        foreach (var relative in SchemaRef().Matches(text).Select(m => m.Groups["p"].Value).Distinct())
        {
            targets.Add(new Target(Path.GetFullPath(relative, dir), assets.Presets[relative]));
        }

        return targets;
    }

    // The preset's command catalog, placed beside the workflow file.
    public static Target CommandsTarget(ISetupAssets assets, Preset preset, string workflowPath) =>
        new(Path.Combine(Path.GetDirectoryName(workflowPath)!, CommandsFile), assets.Presets[preset.Commands]);

    // Existing files whose bytes differ from what the preset would write.
    public static IReadOnlyList<string> Conflicts(IReadOnlyList<Target> targets) =>
        [.. targets.Where(t => File.Exists(t.Path) && !File.ReadAllBytes(t.Path).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(t.Content))).Select(t => t.Path)];

    // Writes the files that are missing; identical ones are kept.
    public static IReadOnlyList<string> Write(IReadOnlyList<Target> targets)
    {
        var written = new List<string>();
        foreach (var target in targets.Where(t => !File.Exists(t.Path)))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target.Path)!);
            File.WriteAllBytes(target.Path, Encoding.UTF8.GetBytes(target.Content));
            written.Add(target.Path);
        }

        return written;
    }

    // The roles and the states of each type, for the line setup prints after writing a workflow.
    public static IReadOnlyList<string> Summary(string workflowText)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(workflowText));
        var lines = new List<string>();
        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
        {
            return lines;
        }

        if (root.Children.TryGetValue(new YamlScalarNode("roles"), out var roles) && roles is YamlSequenceNode sequence)
        {
            lines.Add($"roles: {string.Join(", ", sequence.Children.OfType<YamlScalarNode>().Select(r => r.Value))}");
        }

        if (root.Children.TryGetValue(new YamlScalarNode("types"), out var types) && types is YamlMappingNode typeMap)
        {
            foreach (var (name, body) in typeMap.Children)
            {
                if (body is YamlMappingNode type && type.Children.TryGetValue(new YamlScalarNode("states"), out var states) && states is YamlMappingNode stateMap)
                {
                    lines.Add($"{((YamlScalarNode)name).Value} states: {string.Join(", ", stateMap.Children.Keys.OfType<YamlScalarNode>().Select(s => s.Value))}");
                }
            }
        }

        return lines;
    }

    private static string Scalar(YamlMappingNode entry, string key) =>
        entry.Children.TryGetValue(new YamlScalarNode(key), out var node) && node is YamlScalarNode { Value: { } value } ? value : "";
}
