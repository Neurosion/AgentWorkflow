using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;

// The plugin's PATCH `replace` as the writer relies on it: frontmatter key set to the JSON value; heading content
// (up to the next heading of the same or higher level) swapped, or appended when missing and createTargetIfMissing.
internal static partial class VaultPatch
{
    [GeneratedRegex(@"^(?<hashes>#{1,6})[ \t]+(?<name>.*?)[ \t]*$")]
    private static partial Regex Atx();

    [GeneratedRegex(@"^ {0,3}(`{3,}|~{3,})")]
    private static partial Regex Fence();

    public static string? Apply(string markdown, JsonNode patch)
    {
        if ((string?)patch["operation"] != "replace")
        {
            return null;
        }

        return (string?)patch["targetType"] switch
        {
            "frontmatter" => Frontmatter(markdown, (string)patch["target"]!, patch["value"]),
            "heading" => Heading(markdown, [.. patch["target"]!.AsArray().Select(n => (string)n!)], (string)patch["content"]!, (bool?)patch["createTargetIfMissing"] ?? false),
            _ => null,
        };
    }

    private static string? Frontmatter(string markdown, string key, JsonNode? value)
    {
        var text = markdown.ReplaceLineEndings("\n");
        var end = text.StartsWith("---\n", StringComparison.Ordinal) ? text.IndexOf("\n---\n", 3, StringComparison.Ordinal) : -1;
        if (end < 0)
        {
            return null;
        }

        var map = Load(text[4..(end + 1)]) as YamlMappingNode ?? [];
        var node = Load(value?.ToJsonString() ?? "null") ?? new YamlScalarNode("null");
        var existing = map.Children.Keys.FirstOrDefault(k => k is YamlScalarNode { Value: var v } && v == key);
        map.Children[existing ?? new YamlScalarNode(key)] = node;
        using var writer = new StringWriter();
        new YamlStream(new YamlDocument(map)).Save(writer, assignAnchors: false);
        var yaml = string.Join('\n', writer.ToString().ReplaceLineEndings("\n").Split('\n').Where(l => l != "..." && l.Length > 0));
        return $"---\n{yaml}\n{text[(end + 1)..]}";
    }

    private static YamlNode? Load(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return stream.Documents.Count == 0 ? null : stream.Documents[0].RootNode;
    }

    private static string? Heading(string markdown, IReadOnlyList<string> path, string content, bool create)
    {
        var lines = markdown.ReplaceLineEndings("\n").Split('\n').ToList();
        var headings = Headings(lines);
        var stack = new List<(int Level, string Name)>();
        for (var i = 0; i < headings.Count; i++)
        {
            var (line, level, name) = headings[i];
            stack.RemoveAll(s => s.Level >= level);
            stack.Add((level, name));
            if (!stack.Select(s => s.Name).SequenceEqual(path))
            {
                continue;
            }

            var end = headings.Skip(i + 1).FirstOrDefault(h => h.Level <= level) is { Name: not null } next ? next.Line : lines.Count;
            lines.RemoveRange(line + 1, end - line - 1);
            lines.InsertRange(line + 1, ["", .. content.TrimEnd('\n').Split('\n'), ""]);
            return string.Join('\n', lines);
        }

        return create
            ? $"{markdown.TrimEnd('\n')}\n\n{new string('#', path.Count)} {path[^1]}\n\n{content.TrimEnd('\n')}\n"
            : null;
    }

    private static List<(int Line, int Level, string Name)> Headings(List<string> lines)
    {
        var headings = new List<(int Line, int Level, string Name)>();
        string? open = null;
        for (var i = 0; i < lines.Count; i++)
        {
            if (Fence().Match(lines[i]) is { Success: true } fence)
            {
                open = open is null ? fence.Groups[1].Value : lines[i].Trim().StartsWith(open, StringComparison.Ordinal) ? null : open;
                continue;
            }

            if (open is null && Atx().Match(lines[i]) is { Success: true } m)
            {
                headings.Add((i, m.Groups["hashes"].Length, m.Groups["name"].Value));
            }
        }

        return headings;
    }
}
