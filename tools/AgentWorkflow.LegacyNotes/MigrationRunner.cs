using System.Text.RegularExpressions;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.Obsidian;

namespace AgentWorkflow.LegacyNotes;

public sealed record ApplyResult(int Written, IReadOnlyList<string> Stale, IReadOnlyList<string> Failed, IReadOnlyList<string> NotInReport)
{
    // Every write is a token-checked single-note Write. The runner has no other write path.
    public int WholesaleWrites => 0;
}

public sealed record VerifyResult(
    int Listed, int NotAnItem, IReadOnlyList<string> DecodeFailures, IReadOnlyList<string> UnresolvedParents,
    IReadOnlyList<string> TransitionsRemaining, IReadOnlyList<string> LogCountMismatches);

// dry-run, apply and verify over an IObsidianTransport. The dry run only lists and reads. Apply writes the report's text, one
// token-checked Write per changed note, and never computes a transform of its own.
public sealed partial class MigrationRunner(IObsidianTransport transport, NoteCodec codec, string folder, DeclaredMoves? moves = null)
{
    private readonly LegacyNoteMigrator _migrator = new(codec, moves);

    [GeneratedRegex(@"\A---\r?\n(?:.*\r?\n)*?state:", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HasState();

    [GeneratedRegex(@"^parent:[ \t]*""?\[\[([^\]|#]+)", RegexOptions.Multiline | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Parent();

    private string PathOf(string id) => $"{folder.Trim('/')}/{id}.md";

    private static bool IsItem(string text) => HasState().IsMatch(text);

    private static string? ParentOf(string text) => Parent().Match(text) is { Success: true } m ? m.Groups[1].Value.Trim() : null;

    public async Task<Outcome<MigrationReport>> DryRun(DateTimeOffset at, CancellationToken ct)
    {
        var listed = await transport.List(folder.Trim('/'), null, ct);
        if (!listed.IsOk) return Outcome<MigrationReport>.Fail(listed.Violation!);
        var notes = listed.Value!.OrderBy(n => n.Id, StringComparer.Ordinal).ToList();

        var results = new Dictionary<string, MigrationResult>(StringComparer.Ordinal);
        var decodable = new HashSet<string>(StringComparer.Ordinal);
        var items = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in notes)
        {
            if (!IsItem(n.Text)) continue;
            items.Add(n.Id);
            if (codec.Read(n.Id, n.Text).IsOk) decodable.Add(n.Id);
            results[n.Id] = _migrator.Migrate(n.Id, n.Text);
        }

        BlockUnresolvedParents(notes, results, items);

        var reports = new List<NoteReport>();
        foreach (var n in notes)
        {
            reports.Add(!results.TryGetValue(n.Id, out var r)
                ? new NoteReport(n.Id, n.Token, NoteStatus.NotAnItem, "no state key: not a work item", [], 0, null, null)
                : r switch
                {
                    Migrated m => new NoteReport(n.Id, n.Token, NoteStatus.Changed, null, m.Changes, m.LogEntries, m.NewText, UnifiedDiff.Of(n.Text, m.NewText)),
                    NotMigratable x => new NoteReport(n.Id, n.Token, NoteStatus.NotMigratable, x.Reason, [], 0, null, null),
                    _ => new NoteReport(n.Id, n.Token, NoteStatus.Unchanged, null, [], 0, null, null),
                });
        }

        var status = reports.ToDictionary(r => r.Id, r => r.Status, StringComparer.Ordinal);
        var orphans = new List<OrphanRow>();
        foreach (var n in notes.Where(n => items.Contains(n.Id)))
        {
            if (ParentOf(n.Text) is not { } parent || decodable.Contains(parent)) continue;
            var parentStatus = !status.TryGetValue(parent, out var s) ? "absent" : s == NoteStatus.Changed ? "migrated-in-run" : "not-migratable";
            orphans.Add(new OrphanRow(n.Id, parent, parent, parentStatus));
        }

        var report = new MigrationReport(
            folder.Trim('/'), at, notes.Count, reports.Count(r => r.Status == NoteStatus.Changed), reports.Count(r => r.Status == NoteStatus.Unchanged),
            reports.Count(r => r.Status == NoteStatus.NotMigratable), reports.Count(r => r.Status == NoteStatus.NotAnItem),
            notes.Count(n => n.Text.Contains("\ntransitions:", StringComparison.Ordinal)), items.Count - decodable.Count, reports, orphans);
        return new Outcome<MigrationReport>.Ok(report);
    }

    // A note to be changed whose parent note is absent or not migratable is not migratable for its parent: its parent is never cleared or guessed.
    // Repeats until no note changes status, so a chain of such parents blocks every child below it.
    private static void BlockUnresolvedParents(List<ObsidianNoteEntry> notes, Dictionary<string, MigrationResult> results, HashSet<string> items)
    {
        var parents = notes.Where(n => items.Contains(n.Id)).ToDictionary(n => n.Id, n => ParentOf(n.Text), StringComparer.Ordinal);
        bool changed;
        do
        {
            changed = false;
            foreach (var (id, result) in results.ToList())
            {
                if (result is not Migrated { ChecksParent: true } || parents[id] is not { } parent) continue;
                var why = !items.Contains(parent) ? "absent" : results[parent] is NotMigratable { Blocks: true } ? "not migratable" : null;
                if (why is null) continue;
                results[id] = new NotMigratable($"parent '{parent}' is {why}");
                changed = true;
            }
        }
        while (changed);
    }

    public async Task<ApplyResult> Apply(MigrationReport report, CancellationToken ct)
    {
        var written = 0;
        var stale = new List<string>();
        var failed = new List<string>();
        foreach (var note in report.Notes.Where(n => n.Status == NoteStatus.Changed))
        {
            if (note.NewText is null) { failed.Add($"{note.Id}: the report holds no new text"); continue; }
            var result = await transport.Write(PathOf(note.Id), note.Id, note.Token, note.NewText, ct);
            if (result.IsOk) written++;
            else if (result.Violation!.Code == "stale-token") stale.Add(note.Id);
            else failed.Add($"{note.Id}: {result.Violation.Code} {result.Violation.Message}");
        }
        return new ApplyResult(written, stale, failed, []);
    }

    public async Task<Outcome<VerifyResult>> Verify(MigrationReport? report, CancellationToken ct)
    {
        var listed = await transport.List(folder.Trim('/'), null, ct);
        if (!listed.IsOk) return Outcome<VerifyResult>.Fail(listed.Violation!);
        var decodeFailures = new List<string>();
        var transitions = new List<string>();
        var snapshots = new Dictionary<string, ItemSnapshot>(StringComparer.Ordinal);
        var notItems = 0;
        foreach (var n in listed.Value!)
        {
            if (!IsItem(n.Text)) { notItems++; continue; }
            var read = codec.Read(n.Id, n.Text);
            if (!read.IsOk) { decodeFailures.Add($"{n.Id}: {read.Violation!.Message}"); continue; }
            snapshots[n.Id] = read.Value!;
            if (read.Value!.Fields.ContainsKey(LegacyNoteMigrator.TransitionsKey)) transitions.Add(n.Id);
        }

        var unresolved = snapshots.Values
            .Where(s => s.Fields.GetValueOrDefault(HierarchyFields.Parent) is string p && !snapshots.ContainsKey(p))
            .Select(s => $"{s.Id}: parent '{s.Fields[HierarchyFields.Parent]}'")
            .ToList();

        var mismatches = new List<string>();
        foreach (var note in report?.Notes.Where(n => n.Status == NoteStatus.Changed && n.LogEntries > 0) ?? [])
        {
            var count = snapshots.GetValueOrDefault(note.Id)?.Fields.GetValueOrDefault(TransitionLog.Key) is IReadOnlyCollection<object?> log ? log.Count : -1;
            if (count != note.LogEntries) mismatches.Add($"{note.Id}: log has {count}, report has {note.LogEntries}");
        }
        return new Outcome<VerifyResult>.Ok(new VerifyResult(listed.Value!.Count, notItems, decodeFailures, unresolved, transitions, mismatches));
    }
}
