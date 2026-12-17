using AgentWorkflow.Stores.Obsidian;
using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Stores.Tests;

// What app.metadataCache would hold as `frontmatter` for a note: the YAML block as JSON, plain scalars typed by the core schema,
// quoted ones strings, wiki-link strings kept raw. Null when the note has no block or the block is not a valid mapping.
internal static class FakeFrontmatter
{
    private static readonly Regex Block = new(@"\A---\r?\n((?:.*?\r?\n)??)(?:---|\.\.\.)[ \t]*(?:\r?\n|\z)", RegexOptions.Singleline);

    public static string? Json(string text)
    {
        var match = Block.Match(text);
        if (!match.Success) return null;
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(match.Groups[1].Value));
            if (stream.Documents.Count != 1 || stream.Documents[0].RootNode is not YamlMappingNode root) return null;
            return JsonSerializer.Serialize(Value(root));
        }
        catch (YamlException)
        {
            return null;
        }
    }

    private static object? Value(YamlNode node) => node switch
    {
        YamlScalarNode s => s.Style == ScalarStyle.Plain ? ObsidianNoteCodec.Resolve(s.Value ?? "") : s.Value,
        YamlSequenceNode seq => seq.Children.Select(Value).ToList(),
        YamlMappingNode map => map.Children.ToDictionary(p => ((YamlScalarNode)p.Key).Value ?? "", p => Value(p.Value)),
        _ => null,
    };
}
