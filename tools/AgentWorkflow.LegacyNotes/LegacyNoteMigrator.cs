using System.Globalization;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.LegacyNotes;

public abstract record MigrationResult;

// The note converted: the full new text, what changed, and how many log entries the rebuilt log holds (0 when no log was rebuilt).
// ChecksParent: the note moved from the legacy format, so its parent must decode too (see MigrationRunner); false for a note that only had its log entries renamed.
public sealed record Migrated(string NewText, IReadOnlyList<NoteChange> Changes, int LogEntries, bool ChecksParent = true) : MigrationResult;

// A note the store already decodes with nothing left to convert.
public sealed record Unchanged : MigrationResult;

// A note left untouched, and why.
// Blocks: children of the note are held back too; false when the note already decodes in the current format and only a log entry has no declared move.
public sealed record NotMigratable(string Reason, bool Blocks = true) : MigrationResult;

// Converts one legacy note to the current format (the transforms run in this order; each is a no-op when its key is absent):
//   1. a list section's prose lines and unnumbered bullets become entries (ProseToList), so the part layout reads the note;
//   2. `transitions` becomes `log`, one entry for each, in the form LegacyNames fixes;
//   3. `depends-on` becomes `links.depends-on`;
//   4. `origin: {op, stage}` becomes `origin-op: "<op>:<id>"`; `lease: null` and `next-child` are dropped;
//   5. with a DeclaredMoves table, each `legacy` log entry (rebuilt here, or left by an earlier run) takes the trigger the workflow declares for its
//      type, from, to and role; an unmatched entry makes the whole note NotMigratable. A note with no `transitions` is converted in this step alone;
//   6. the store must decode the result, else the note is NotMigratable and left as it was.
// Steps 2-4 apply to a note that holds `transitions` (a legacy note); step 1 applies to any note. A key the migrator does not list
// stays as written: the codec carries any frontmatter key, so only the final decode check can refuse a note for it.
public sealed class LegacyNoteMigrator(NoteCodec codec, DeclaredMoves? moves = null)
{
    public const string TransitionsKey = "transitions";

    public MigrationResult Migrate(string id, string text)
    {
        var prose = ProseToList.Apply(text, codec.ListParts);
        if (!prose.IsOk) return new NotMigratable(prose.Violation!.Message);
        var (bodyText, changes) = prose.Value;
        var all = new List<NoteChange>(changes);

        var read = codec.Read(id, bodyText);
        if (!read.IsOk) return new NotMigratable(read.Violation!.Message);
        var item = read.Value!;

        var logEntries = 0;
        var finalText = bodyText;
        if (item.Fields.ContainsKey(TransitionsKey))
        {
            var converted = Convert(id, item, all);
            if (!converted.IsOk) return new NotMigratable(converted.Violation!.Message);
            logEntries = converted.Value!.Log;
            var rendered = codec.Render(id, bodyText, converted.Value.Image);
            if (!rendered.IsOk) return new NotMigratable(rendered.Violation!.Message);
            finalText = rendered.Value!;
            var check = codec.Read(id, finalText);
            if (!check.IsOk) return new NotMigratable(check.Violation!.Message);
        }
        else if (moves is not null && item.Fields.TryGetValue(TransitionLog.Key, out var tree))
        {
            var renamed = Rename(id, item, tree, all);
            if (!renamed.IsOk) return new NotMigratable(renamed.Violation!.Message, Blocks: false);
            if (renamed.Value is { } image)
            {
                logEntries = TransitionLog.Decode(image.Fields[TransitionLog.Key]).Value!.Entries.Count;
                var rendered = codec.Render(id, bodyText, image);
                if (!rendered.IsOk) return new NotMigratable(rendered.Violation!.Message, Blocks: false);
                finalText = rendered.Value!;
                var check = codec.Read(id, finalText);
                if (!check.IsOk) return new NotMigratable(check.Violation!.Message, Blocks: false);
                return finalText == text ? new Unchanged() : new Migrated(finalText, all, logEntries, ChecksParent: false);
            }
        }

        MigrationResult result = finalText == text ? new Unchanged() : new Migrated(finalText, all, logEntries);
        return result;
    }

    private sealed record Converted(ItemSnapshot Image, int Log);

    private Outcome<Converted> Convert(string id, ItemSnapshot item, List<NoteChange> changes)
    {
        var type = item.Fields.GetValueOrDefault(HierarchyFields.Type) as string ?? "";
        var dropped = new SortedSet<string>(StringComparer.Ordinal);
        var log = LogOf(id, type, item.Fields[TransitionsKey], dropped);
        if (!log.IsOk) return Outcome<Converted>.Fail(log.Violation!);
        var entries = log.Value!;
        var legacyCount = entries.Count;

        // A note the live server touched before it was migrated holds both: legacy entries come first, the server's log entries follow.
        if (item.Fields.TryGetValue(TransitionLog.Key, out var existingTree))
        {
            var existing = TransitionLog.Decode(existingTree);
            if (!existing.IsOk) return Outcome<Converted>.Fail("both-formats", $"Item '{id}' holds both '{TransitionsKey}' and '{TransitionLog.Key}', and the log does not decode: {existing.Violation!.Message}");
            var overlap = Overlap(entries, existing.Value!.Entries);
            if (overlap is not null) return Outcome<Converted>.Fail("both-formats-overlap", $"Item '{id}': '{TransitionsKey}' and '{TransitionLog.Key}' overlap ({overlap}).");
            entries = [.. entries, .. existing.Value.Entries];
        }
        var resolved = Resolve(id, type, entries);
        if (!resolved.IsOk) return Outcome<Converted>.Fail(resolved.Violation!);
        entries = resolved.Value!;

        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in item.Fields)
        {
            switch (key)
            {
                case TransitionsKey:
                    fields[TransitionLog.Key] = TransitionLog.Encode(new TransitionLog(entries));
                    changes.Add(new NoteChange("transitions-to-log", $"{legacyCount} transitions", $"{entries.Count} log entries"));
                    if (dropped.Count > 0) changes.Add(new NoteChange("transition-keys-dropped", string.Join(", ", dropped)));
                    break;
                case "log":
                    break; // merged above, written at the position of `transitions`
                case "depends-on":
                    var ids = Ids(value);
                    if (ids is null) return Outcome<Converted>.Fail("bad-depends-on", $"Item '{id}': 'depends-on' is not a list of ids.");
                    var links = fields.GetValueOrDefault(Relations.Key) as Dictionary<string, object?> ?? [];
                    links["depends-on"] = ids.Cast<object?>().ToList();
                    fields[Relations.Key] = links;
                    changes.Add(new NoteChange("depends-on-to-links", string.Join(", ", ids), string.Join(", ", ids)));
                    break;
                case "origin":
                    if (value is not IReadOnlyDictionary<string, object?> map || map.GetValueOrDefault("op") is not string { Length: > 0 } op)
                        return Outcome<Converted>.Fail("bad-origin", $"Item '{id}': 'origin' has no 'op'.");
                    fields[SystemParts.OriginOp] = $"{op}:{id}";
                    changes.Add(new NoteChange("origin-to-origin-op", Describe(value), $"{op}:{id}"));
                    break;
                case "lease" when value is null:
                    changes.Add(new NoteChange("lease-dropped"));
                    break;
                case "next-child":
                    changes.Add(new NoteChange("next-child-dropped", Describe(value)));
                    break;
                default:
                    fields[key] = value;
                    break;
            }
        }
        return new Outcome<Converted>.Ok(new Converted(item with { Fields = fields }, entries.Count));
    }

    // The note with its `legacy` log entries renamed, or null when it holds none. Fails when an entry has no declared move.
    private Outcome<ItemSnapshot?> Rename(string id, ItemSnapshot item, object? tree, List<NoteChange> changes)
    {
        var decoded = TransitionLog.Decode(tree);
        if (!decoded.IsOk) return Outcome<ItemSnapshot?>.Fail(decoded.Violation!);
        var before = decoded.Value!.Entries;
        var legacy = before.Count(IsLegacy);
        if (legacy == 0) return new Outcome<ItemSnapshot?>.Ok(null);
        var type = item.Fields.GetValueOrDefault(HierarchyFields.Type) as string ?? "";
        var resolved = Resolve(id, type, [.. before]);
        if (!resolved.IsOk) return Outcome<ItemSnapshot?>.Fail(resolved.Violation!);
        var fields = new Dictionary<string, object?>(item.Fields, StringComparer.Ordinal) { [TransitionLog.Key] = TransitionLog.Encode(new TransitionLog(resolved.Value!)) };
        changes.Add(new NoteChange("log-moves-resolved", $"{legacy} legacy entries", $"{legacy} declared moves"));
        return new Outcome<ItemSnapshot?>.Ok(item with { Fields = fields });
    }

    private static bool IsLegacy(LogEntry e) => e.Action.EndsWith("/" + LegacyNames.Trigger, StringComparison.Ordinal);

    // Every `legacy` entry takes its declared trigger; the rest stay. All unmatched moves of the note are named, once each.
    private Outcome<List<LogEntry>> Resolve(string id, string type, List<LogEntry> entries)
    {
        if (moves is null) return new Outcome<List<LogEntry>>.Ok(entries);
        var result = new List<LogEntry>(entries.Count);
        var failures = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (!IsLegacy(e)) { result.Add(e); continue; }
            var entryType = e.Action.Contains(':') ? e.Action[..e.Action.IndexOf(':')] : type;
            var trigger = moves.TriggerOf(entryType, e.From, e.To, e.Actor, e.Counted);
            if (!trigger.IsOk) { failures.Add(trigger.Violation!.Message); continue; }
            result.Add(e with { Action = $"{entryType}:{e.From}/{trigger.Value}" });
        }
        return failures.Count == 0
            ? new Outcome<List<LogEntry>>.Ok(result)
            : Outcome<List<LogEntry>>.Fail("move-not-declared", $"Item '{id}': {string.Join("; ", failures)}");
    }

    // Null when the two histories are disjoint and ordered; else why they are not. Same move at the same instant, or a log entry older than the last legacy one.
    private static string? Overlap(List<LogEntry> legacy, IReadOnlyList<LogEntry> log)
    {
        if (legacy.Count == 0 || log.Count == 0) return null;
        var last = legacy.Max(e => e.At);
        foreach (var e in log)
        {
            if (legacy.Any(l => l.At == e.At && l.From == e.From && l.To == e.To && l.Actor == e.Actor)) return $"duplicate move {e.From} to {e.To} at {e.At}";
            if (e.At < last) return $"log entry at {e.At} precedes legacy entry at {last}";
        }
        return null;
    }

    private static Outcome<List<LogEntry>> LogOf(string id, string type, object? transitions, SortedSet<string> dropped)
    {
        if (transitions is null) return new Outcome<List<LogEntry>>.Ok([]);
        if (transitions is not IEnumerable<object?> list || transitions is string)
            return Outcome<List<LogEntry>>.Fail("bad-transitions", $"Item '{id}': '{TransitionsKey}' is not a list.");
        var entries = new List<LogEntry>();
        var i = 0;
        foreach (var raw in list)
        {
            i++;
            if (raw is not IReadOnlyDictionary<string, object?> t
                || t.GetValueOrDefault("from") is not string from || t.GetValueOrDefault("to") is not string to
                || t.GetValueOrDefault("role") is not string { Length: > 0 } role
                || t.GetValueOrDefault("actor") is not string actor
                || t.GetValueOrDefault("at") is not string at
                || !DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when))
                return Outcome<List<LogEntry>>.Fail("bad-transition", $"Item '{id}': {TransitionsKey}[{i}] needs from, to, role, actor and an ISO 'at'.");
            foreach (var key in t.Keys.Where(k => k is not ("from" or "to" or "role" or "actor" or "at" or "op"))) dropped.Add(key);
            entries.Add(new LogEntry(LegacyNames.Action(type, from), from, to, role, when.ToUnixTimeMilliseconds(), from != to, actor));
        }
        return new Outcome<List<LogEntry>>.Ok(entries);
    }

    private static List<string>? Ids(object? value) => value switch
    {
        null => [],
        string { Length: > 0 } s => [s],
        IEnumerable<object?> list when list.All(x => x is string { Length: > 0 }) => [.. list.Cast<string>()],
        _ => null,
    };

    private static string Describe(object? value) => System.Text.Json.JsonSerializer.Serialize(value);
}
