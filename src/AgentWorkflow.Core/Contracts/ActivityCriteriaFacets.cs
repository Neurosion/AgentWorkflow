using System.Collections;
using System.Globalization;

namespace AgentWorkflow.Core.Contracts;

public sealed record ActivityFinding(string Title, string Text);

// Findings: set by a review whose feedback is `activity-records` (title and text per finding); null otherwise.
// LogEntry: position in the item's transition log of the move that wrote this record (set by the engine on a send-back); null when none.
public sealed record ActivityRecord(
    string Kind, string Outcome, string? Note, string Actor, DateTimeOffset At, DateTimeOffset? ResolvedAt, string? Ref, IReadOnlyList<ActivityFinding>? Findings = null, int? LogEntry = null)
{
    public bool IsResolved => ResolvedAt is not null;
}

// Facet: review/question/answer records, oldest first.
public sealed record Activities(IReadOnlyList<ActivityRecord> Items) : IItemFacet<Activities>
{
    public static string Key => "activities";

    public static Activities Empty { get; } = new([]);

    public Activities Append(ActivityRecord record) => new([.. Items, record]);

    // Resolves every unresolved record of the kind (and outcome, when given).
    public Activities Resolve(string kind, string? outcome, DateTimeOffset at) =>
        new([.. Items.Select(a => !a.IsResolved && a.Kind == kind && (outcome is null || a.Outcome == outcome) ? a with { ResolvedAt = at } : a)]);

    public bool HasUnresolved(string kind, string? outcome) =>
        Items.Any(a => !a.IsResolved && a.Kind == kind && (outcome is null || a.Outcome == outcome));

    public static object? Encode(Activities value) => value.Items.Select(a =>
    {
        var map = new Dictionary<string, object?>
        {
            ["kind"] = a.Kind,
            ["outcome"] = a.Outcome,
            ["actor"] = a.Actor,
            ["at"] = a.At.ToString("o", CultureInfo.InvariantCulture),
        };
        if (a.Note is not null) map["note"] = a.Note;
        if (a.ResolvedAt is { } r) map["resolved-at"] = r.ToString("o", CultureInfo.InvariantCulture);
        if (a.Ref is not null) map["ref"] = a.Ref;
        if (a.LogEntry is { } entry) map["log-entry"] = (long)entry;
        if (a.Findings is { Count: > 0 } f) map["findings"] = f.Select(x => (object?)new Dictionary<string, object?> { ["title"] = x.Title, ["text"] = x.Text }).ToList();
        return (object?)map;
    }).ToList();

    public static Outcome<Activities> Decode(object? tree)
    {
        if (tree is null) return new Outcome<Activities>.Ok(Empty);
        if (tree is string || tree is not IEnumerable entries) return Bad("must be a list");
        var items = new List<ActivityRecord>();
        foreach (var entry in entries)
        {
            if (entry is not IDictionary map) return Bad("entries must be objects");
            var kind = Str(map, "kind"); var outcome = Str(map, "outcome"); var actor = Str(map, "actor");
            if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(outcome) || string.IsNullOrWhiteSpace(actor)) return Bad("kind, outcome and actor are required");
            if (!Time(map, "at", out var at) || at is null) return Bad("'at' must be a timestamp");
            if (!Time(map, "resolved-at", out var resolved)) return Bad("'resolved-at' must be a timestamp");
            var findings = new List<ActivityFinding>();
            if (map["findings"] is IEnumerable list and not string)
                foreach (var f in list)
                {
                    if (f is not IDictionary fm || fm["title"] is not string ft || fm["text"] is not string fx) return Bad("findings must be objects with title and text");
                    findings.Add(new(ft, fx));
                }
            items.Add(new(kind, outcome, Str(map, "note"), actor, at.Value, resolved, Str(map, "ref"), findings.Count > 0 ? findings : null,
                map["log-entry"] is long or int ? Convert.ToInt32(map["log-entry"], CultureInfo.InvariantCulture) : null));
        }
        return new Outcome<Activities>.Ok(new(items));
    }

    private static string? Str(IDictionary map, string key) => map[key] as string;

    // Absent => ok with null; present but unparsable => false.
    private static bool Time(IDictionary map, string key, out DateTimeOffset? value)
    {
        value = null;
        if (map[key] is null) return true;
        if (map[key] is string s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)) { value = t; return true; }
        return false;
    }

    private static Outcome<Activities> Bad(string why) => Outcome<Activities>.Fail("invalid-facet", $"'{Key}' {why}.");
}
