using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

public sealed record NoteSection(string Name, int Level, string Content);

// Frontmatter + body split and ATX sections. Problems are reported, never thrown: notes are hand-edited.
public sealed partial class MarkdownNote
{
    // H1 is the note title; sections start at H2 so the title heading doesn't swallow the whole body.
    private const int SectionLevel = 2;

    private MarkdownNote(YamlMappingNode frontmatter, string body, IReadOnlyList<string> problems)
    {
        Frontmatter = frontmatter;
        Body = body;
        Problems = problems;
        Sections = ParseSections(body);
    }

    public YamlMappingNode Frontmatter { get; }

    public string Body { get; }

    public IReadOnlyList<NoteSection> Sections { get; }

    public IReadOnlyList<string> Problems { get; }

    [GeneratedRegex(@"^(?<hashes>#{1,6})[ \t]+(?<text>.*?)(?:[ \t]+#+)?[ \t]*$")]
    private static partial Regex AtxHeading();

    public static MarkdownNote Parse(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var text = markdown.TrimStart('﻿').ReplaceLineEndings("\n");
        if (!text.StartsWith("---\n", StringComparison.Ordinal))
        {
            return new([], text, ["Note has no frontmatter."]);
        }

        var close = text.IndexOf("\n---\n", 3, StringComparison.Ordinal);
        var closeAtEnd = text.EndsWith("\n---", StringComparison.Ordinal) && text.Length >= 7 ? text.Length - 4 : -1;
        var end = close >= 0 ? close : closeAtEnd;
        if (end < 0)
        {
            return new([], text, ["Frontmatter is not terminated."]);
        }

        var yaml = text[4..(end + 1)];
        var body = end + 5 <= text.Length ? text[(end + 5)..] : "";
        return LoadYaml(yaml) switch
        {
            (YamlMappingNode map, null) => new(map, body, []),
            (_, var problem) => new([], body, [problem ?? "Frontmatter is not a mapping."]),
        };
    }

    public YamlNode? Get(string key) => Frontmatter.Get(key);

    public IReadOnlyDictionary<string, string> FirstSections()
    {
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var s in Sections)
        {
            sections.TryAdd(s.Name, s.Content);
        }

        return sections;
    }

    private static (YamlNode? Root, string? Problem) LoadYaml(string yaml)
    {
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(yaml));
            return stream.Documents.Count switch
            {
                0 => (new YamlMappingNode(), null),
                1 => (stream.Documents[0].RootNode, stream.Documents[0].RootNode is YamlMappingNode ? null : "Frontmatter is not a mapping."),
                _ => (null, "Frontmatter holds more than one YAML document."),
            };
        }
        // YamlDotNet's scanner throws InvalidOperationException on some malformed input.
        catch (Exception e) when (e is YamlException or InvalidOperationException or ArgumentException)
        {
            return (null, $"Frontmatter is not valid YAML: {e.Message}");
        }
    }

    private static List<NoteSection> ParseSections(string body)
    {
        var lines = body.Split('\n');
        var headings = new List<(int Line, int Level, string Name)>();
        foreach (var (line, index) in CodeFence.OutsideFences(lines))
        {
            if (AtxHeading().Match(line) is { Success: true } m && m.Groups["text"].Value.Trim() is { Length: > 0 } name)
            {
                headings.Add((index, m.Groups["hashes"].Length, name));
            }
        }

        var sections = new List<NoteSection>();
        for (var i = 0; i < headings.Count; i++)
        {
            var (start, level, name) = headings[i];
            if (level < SectionLevel)
            {
                continue;
            }

            var end = headings.Skip(i + 1).FirstOrDefault(h => h.Level <= level) is { Name: not null } next ? next.Line : lines.Length;
            var content = string.Join('\n', lines[(start + 1)..end]).Trim('\n').TrimEnd();
            sections.Add(new(name, level, content));
        }

        return sections;
    }
}
