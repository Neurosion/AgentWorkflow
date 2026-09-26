using System.Text.RegularExpressions;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Infrastructure.Obsidian.Reading;

namespace AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;

// Links are children that already have their own note (half-migrated parent); the reader resolves them.
public sealed record LegacyChildren(IReadOnlyList<WorkItem> Embedded, IReadOnlyList<WorkItemId> Links, IReadOnlyList<Violation> Unparseable);

// Each bullet becomes one whole child, a link, or a legacy-unparseable violation. Never a partial child, never a guess.
public sealed partial class LegacyNoteParser(LegacyReadingOptions options)
{
    public const string TasksSection = "Tasks";
    public const string FlagsSection = "Flags";
    public const string DescriptionSection = "Description";
    private const int LegacySectionLevel = 2;
    private const int MessageExcerpt = 120;

    [GeneratedRegex(@"^\s+[-*+] ")]
    private static partial Regex SubBullet();

    [GeneratedRegex(@"^[-*+] ")]
    private static partial Regex Bullet();

    [GeneratedRegex(@"^ {0,3}(`{3,}|~{3,})")]
    private static partial Regex Fence();

    [GeneratedRegex(@"^\[\[[^\[\]]+\]\]$")]
    private static partial Regex LinkOnly();

    [GeneratedRegex(@"^\*\*(?<id>[^*]+)\*\*:\s*(?<rest>.*)$")]
    private static partial Regex TaskHead();

    [GeneratedRegex(@"^\*\*F-(?<n>\d+)\*\*\s*\((?<meta>[^()]*)\):\s*(?<summary>\S.*)$")]
    private static partial Regex FlagHead();

    [GeneratedRegex(@"(?<![\w-])status:\s*(?<status>[A-Za-z][\w-]*)")]
    private static partial Regex Status();

    [GeneratedRegex(@"(?<![\w-])depends-on:(?<rest>.*)$")]
    private static partial Regex DependsOn();

    [GeneratedRegex(@"(?<![\w-])scope:(?<rest>.*)$")]
    private static partial Regex ScopeField();

    [GeneratedRegex(@"`(?<glob>[^`]+)`")]
    private static partial Regex Code();

    [GeneratedRegex(@"^(?<parent>.+)-[A-Za-z]+\d+$")]
    private static partial Regex ChildSuffix();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    // Embedded ids are `<parent>-<suffix><n>`, so the only note that can hold one is named by stripping the suffix.
    public static WorkItemId? ParentOf(WorkItemId child)
    {
        ArgumentNullException.ThrowIfNull(child);
        return ChildSuffix().Match(child.Value) is { Success: true } m ? Wikilink.TryId(m.Groups["parent"].Value) : null;
    }

    public static bool CanEmbed(WorkItemId parent, string child)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(child);
        return child.StartsWith(parent.Value + "-", StringComparison.Ordinal) && child.Length > parent.Value.Length + 1;
    }

    public ItemTypeName? TypeOf(WorkItemId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return options.TypeByIdPattern
            .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Type) && LegacyIdPatterns.Compile(p.Pattern)?.IsMatch(id.Value) == true)
            is { } match
            ? new ItemTypeName(match.Type)
            : null;
    }

    public LegacyChildren Parse(WorkItemId parent, MarkdownNote note)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(note);
        var embedded = new List<WorkItem>();
        var links = new List<WorkItemId>();
        var unparseable = new List<Violation>();
        var seen = new HashSet<WorkItemId>();
        foreach (var section in note.Sections.Where(s => s.Level == LegacySectionLevel && s.Name is TasksSection or FlagsSection))
        {
            foreach (var bullet in Bullets(section.Content))
            {
                var parsed = LinkOf(bullet) is { } link ? new Parsed(link, null)
                    : section.Name == TasksSection ? Task(parent, bullet)
                    : Flag(parent, bullet);
                if (parsed is null || !seen.Add(parsed.Id))
                {
                    var first = bullet[0].Length > MessageExcerpt ? bullet[0][..MessageExcerpt] + "…" : bullet[0];
                    unparseable.Add(new(ViolationCode.LegacyUnparseable, $"Unparseable '## {section.Name}' bullet: '{first}'.", parent.Value));
                }
                else if (parsed.Child is { } child)
                {
                    embedded.Add(child);
                }
                else
                {
                    links.Add(parsed.Id);
                }
            }
        }

        return new(embedded, links, unparseable);
    }

    private static WorkItemId? LinkOf(IReadOnlyList<string> bullet) =>
        bullet.Count == 1 && Bullet().Replace(bullet[0], "").Trim() is var text && LinkOnly().IsMatch(text) ? Wikilink.TryParse(text) : null;

    private Parsed? Task(WorkItemId parent, IReadOnlyList<string> bullet)
    {
        var (head, segments) = Split(bullet);
        if (TaskHead().Match(head) is not { Success: true } m || ChildId(parent, m.Groups["id"].Value) is not { } id)
        {
            return null;
        }

        var rest = m.Groups["rest"].Value;
        var inHead = Status().Match(rest);
        var status = inHead.Success ? inHead : segments.Select(s => Status().Match(s)).FirstOrDefault(s => s.Success);
        var dependsOn = Field(DependsOn(), rest, segments);
        var scopeText = Field(ScopeField(), rest, segments);
        var titleEnd = new[] { inHead, DependsOn().Match(rest), ScopeField().Match(rest) }
            .Where(f => f.Success).Select(f => f.Index).DefaultIfEmpty(rest.Length).Min();
        var title = rest[..titleEnd].Trim().TrimEnd('.').Trim();
        var deps = dependsOn is null ? [] : Links(dependsOn);
        var scope = scopeText is null ? FileScope.Empty : FileScope.Create(Code().Matches(scopeText).Select(c => c.Groups["glob"].Value)) switch
        {
            Outcome<FileScope>.Ok ok => ok.Value,
            _ => null,
        };
        if (status is null || title.Length == 0 || deps is null || scope is null)
        {
            return null;
        }

        return new(id, Child(id, options.TaskType, title, status.Groups["status"].Value, parent, bullet, scope, deps));
    }

    private Parsed? Flag(WorkItemId parent, IReadOnlyList<string> bullet)
    {
        var (head, _) = Split(bullet);
        if (FlagHead().Match(head) is not { Success: true } m || !int.TryParse(m.Groups["n"].Value, out var n))
        {
            return null;
        }

        var meta = m.Groups["meta"].Value.Split(',', StringSplitOptions.TrimEntries);
        if (meta.Length is < 3 or > 4 || meta.Any(string.IsNullOrEmpty) || ChildId(parent, $"{parent.Value}-{options.FlagIdSuffix}{n}") is not { } id)
        {
            return null;
        }

        return new(id, Child(id, options.FlagType, m.Groups["summary"].Value.Trim(), meta[0], parent, bullet, FileScope.Empty, []));
    }

    private static WorkItem Child(
        WorkItemId id, string type, string title, string status, WorkItemId parent, IReadOnlyList<string> bullet, FileScope scope, IEnumerable<WorkItemId> deps) =>
        new(
            id,
            new ItemTypeName(type),
            title,
            new StateName(status),
            parent,
            scope: scope,
            relations: deps.Distinct().Select(d => new Relation(RelationKind.DependsOn, d)),
            sections: [KeyValuePair.Create(new SectionName(DescriptionSection), string.Join('\n', bullet))]);

    private static WorkItemId? ChildId(WorkItemId parent, string text) =>
        text.Trim() is var trimmed && CanEmbed(parent, trimmed) ? Wikilink.TryId(trimmed) : null;

    private static string? Field(Regex field, string head, IEnumerable<string> segments) =>
        field.Match(head) is { Success: true } inHead
            ? inHead.Groups["rest"].Value
            : segments.Select(s => field.Match(s)).FirstOrDefault(s => s.Success && s.Index == 0)?.Groups["rest"].Value;

    private static List<WorkItemId>? Links(string text) => Wikilink.FindAll(text).Select(Wikilink.TryParse).AllOrNull();

    // Head = the bullet's own text; segments = its nested bullets. Each collapsed to one line.
    private static (string Head, List<string> Segments) Split(IReadOnlyList<string> bullet)
    {
        var head = new List<string> { Bullet().Replace(bullet[0], "") };
        var segments = new List<List<string>>();
        foreach (var line in bullet.Skip(1))
        {
            if (SubBullet().IsMatch(line))
            {
                segments.Add([SubBullet().Replace(line, "")]);
            }
            else if (segments.Count > 0)
            {
                segments[^1].Add(line);
            }
            else
            {
                head.Add(line);
            }
        }

        return (Collapse(head), [.. segments.Select(Collapse)]);
    }

    private static string Collapse(IEnumerable<string> lines) => Whitespace().Replace(string.Join(' ', lines), " ").Trim();

    // A bullet runs from a column-0 marker through its indented or blank continuation lines.
    private static IEnumerable<IReadOnlyList<string>> Bullets(string content)
    {
        List<string>? current = null;
        string? fence = null;
        foreach (var line in content.Split('\n'))
        {
            if (fence is not null)
            {
                if (line.TrimStart().StartsWith(fence, StringComparison.Ordinal) && line.Trim().Trim(fence[0]).Length == 0)
                {
                    fence = null;
                }

                continue;
            }

            if (current is not null && (line.Length == 0 || char.IsWhiteSpace(line[0])))
            {
                current.Add(line);
                continue;
            }

            if (current is not null)
            {
                yield return Trimmed(current);
                current = null;
            }

            if (Fence().Match(line) is { Success: true } open)
            {
                fence = open.Groups[1].Value;
            }
            else if (Bullet().IsMatch(line))
            {
                current = [line];
            }
        }

        if (current is not null)
        {
            yield return Trimmed(current);
        }
    }

    private static List<string> Trimmed(List<string> lines)
    {
        var end = lines.Count;
        while (end > 1 && string.IsNullOrWhiteSpace(lines[end - 1]))
        {
            end--;
        }

        return [.. lines.Take(end).Select(l => l.TrimEnd())];
    }

    private sealed record Parsed(WorkItemId Id, WorkItem? Child);
}
