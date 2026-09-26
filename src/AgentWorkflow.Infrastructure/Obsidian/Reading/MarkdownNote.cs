using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

public sealed record NoteSection(string Name, int Level, string Content);

// Frontmatter + body split and ATX sections. Problems are reported, never thrown: notes are hand-edited.
public sealed class MarkdownNote
{
    // H1 is the note title; sections start at H2 so the title heading doesn't swallow the whole body.
    private const int SectionLevel = 2;
    private const int MaxHeadingLevel = 6;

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

    private static readonly ObsidianReadingOptions Defaults = new();

    public static MarkdownNote Parse(string markdown) => Parse(markdown, Defaults);

    public static MarkdownNote Parse(string markdown, ObsidianReadingOptions limits)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        ArgumentNullException.ThrowIfNull(limits);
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
        return (Guard(yaml, limits) is { } rejected ? (null, rejected) : LoadYaml(yaml)) switch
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
            return (null, InvalidYaml(e));
        }
    }

    // YamlDotNet's representation model recurses per nesting level (load, hashing of complex keys) and a stack
    // overflow can't be caught. The event parser is iterative, so it checks shape before anything recurses.
    private static string? Guard(string yaml, ObsidianReadingOptions limits)
    {
        if (yaml.Length > limits.MaxFrontmatterLength)
        {
            return $"Frontmatter is longer than {limits.MaxFrontmatterLength} characters.";
        }

        var open = new Stack<Container>();
        try
        {
            var parser = new Parser(new StringReader(yaml));
            while (parser.MoveNext())
            {
                var e = parser.Current;
                if (e is NodeEvent or AnchorAlias && open.TryPeek(out var parent) && parent.NextIsKey() && e is not Scalar)
                {
                    return "Frontmatter has a key that is not plain text.";
                }

                switch (e)
                {
                    case MappingStart or SequenceStart when open.Count >= limits.MaxFrontmatterDepth:
                        return $"Frontmatter is nested deeper than {limits.MaxFrontmatterDepth} levels.";
                    case MappingStart:
                        open.Push(new Container(true));
                        break;
                    case SequenceStart:
                        open.Push(new Container(false));
                        break;
                    case MappingEnd or SequenceEnd:
                        open.Pop();
                        break;
                }
            }
        }
        catch (Exception e) when (e is YamlException or InvalidOperationException or ArgumentException)
        {
            return InvalidYaml(e);
        }

        return null;
    }

    private static string InvalidYaml(Exception e) => $"Frontmatter is not valid YAML: {e.Message}";

    private static List<NoteSection> ParseSections(string body)
    {
        var lines = body.Split('\n');
        var headings = new List<(int Line, int Level, string Name)>();
        foreach (var (line, index) in CodeFence.OutsideFences(lines))
        {
            if (AtxHeading(line) is { } heading)
            {
                headings.Add((index, heading.Level, heading.Name));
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

    // 1-6 '#', whitespace, text, optional closing '#'s after whitespace. Hand-rolled: the regex form
    // backtracks quadratically on long whitespace runs.
    private static (int Level, string Name)? AtxHeading(string line)
    {
        var level = 0;
        while (level < line.Length && line[level] == '#')
        {
            level++;
        }

        if (level is 0 or > MaxHeadingLevel || level == line.Length || line[level] is not (' ' or '\t'))
        {
            return null;
        }

        var text = line.AsSpan(level).Trim(" \t");
        var beforeClosing = text.TrimEnd('#');
        if (beforeClosing.Length < text.Length && beforeClosing.Length > 0 && beforeClosing[^1] is ' ' or '\t')
        {
            text = beforeClosing;
        }

        return text.Trim().ToString() is { Length: > 0 } name ? (level, name) : null;
    }

    // Mapping children alternate key, value; counts nodes seen so the next one's role is known.
    private sealed class Container(bool mapping)
    {
        private int _children;

        public bool NextIsKey() => mapping && _children++ % 2 == 0;
    }
}
