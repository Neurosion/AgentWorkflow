using AgentWorkflow.LegacyNotes;
using Shouldly;
using Xunit;

namespace AgentWorkflow.LegacyNotes.Tests;

// P1-P6, A1-A4, V1 over a folder-backed recording transport.
public sealed class RunnerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aw-legacy-runner").FullName;
    private readonly string _out = Directory.CreateTempSubdirectory("aw-legacy-report").FullName;
    private readonly FolderTransport _transport;
    private readonly MigrationRunner _runner;

    public RunnerTests()
    {
        _transport = new FolderTransport(_dir);
        _runner = new MigrationRunner(_transport, TestLayout.Codec(), "work-items");
        _transport.Put("S1", Lf(Fixtures.ProseStory));
        _transport.Put("T1", Lf(Fixtures.LegacyTask));
        _transport.Put("C1", Lf(Fixtures.CurrentTask));
        _transport.Put("BAD", Lf(Fixtures.Unconvertible));
        _transport.Put("T3", Lf(Fixtures.LegacyTask).Replace("parent: \"[[S1]]\"", "parent: \"[[BAD]]\""));
        _transport.Put("root-counters", Lf(Fixtures.NotAnItem));
    }

    public void Dispose()
    {
        Directory.Delete(_dir, true);
        Directory.Delete(_out, true);
    }

    private static string Lf(string s) => s.Replace("\r\n", "\n");

    private async Task<MigrationReport> DryRun() => (await _runner.DryRun(DateTimeOffset.UnixEpoch, CancellationToken.None)).Value!;

    [Fact]
    public void L12_dry_run_counts_notes_over_the_store_note_limit_in_utf8_bytes()
    {
        static NoteReport Note(string id, string text) => new(id, 0, NoteStatus.Changed, null, [], 0, text, null);
        var max = AgentWorkflow.Stores.Obsidian.ObsidianStoreModule.MaxNoteBytes;
        var report = new MigrationReport("f", DateTimeOffset.UnixEpoch, 3, 3, 0, 0, 0, 0, 0,
            [Note("at", new string('a', max)), Note("over", new string('a', max + 1)), Note("wide", new string('中', max / 3 + 1))], []);

        report.OverNoteLimit().ShouldBe(["over", "wide"]);
    }

    [Fact]
    public async Task P1_report_holds_totals_and_each_changed_note_with_token_and_diff()
    {
        var report = await DryRun();
        File.WriteAllText(Path.Combine(_out, "r.json"), report.ToJson());
        File.WriteAllText(Path.Combine(_out, "r.md"), report.ToMarkdown());

        report.Listed.ShouldBe(6);
        (report.Changed + report.Unchanged + report.NotMigratable + report.NotAnItem).ShouldBe(report.Listed);
        report.Changed.ShouldBe(2);
        foreach (var n in report.Notes.Where(n => n.Status == NoteStatus.Changed))
        {
            n.Token.ShouldBe(FolderTransport.TokenOf(_transport.Text(n.Id)));
            n.Diff.ShouldNotBeNullOrWhiteSpace();
        }
        var md = File.ReadAllText(Path.Combine(_out, "r.md"));
        md.ShouldContain("T1");
        md.ShouldContain("@@");
        Path.GetFullPath(_out).ShouldNotStartWith(Path.GetFullPath(_dir));
    }

    [Fact]
    public async Task P2_prose_to_list_section_lists_the_line_before_and_after()
    {
        var md = (await DryRun()).ToMarkdown();
        md.ShouldContain("Prose-to-list");
        md.ShouldContain("(carried over from WI-075, unchanged in substance");
    }

    [Fact]
    public async Task P3_dry_run_only_lists_and_leaves_every_note_byte_identical()
    {
        var before = _transport.Checksums();
        await DryRun();
        _transport.Calls.Distinct().Order().ShouldBe(["List"]);
        _transport.Checksums().ShouldBe(before);
    }

    [Fact]
    public async Task P4_orphan_table_lists_old_new_parent_and_its_status()
    {
        var report = await DryRun();
        var row = report.Orphans.Single(o => o.Id == "T3");
        row.OldParent.ShouldBe("BAD");
        row.NewParent.ShouldBe("BAD");
        row.ParentStatus.ShouldBe("not-migratable");
        report.ToMarkdown().ShouldContain("BAD");
    }

    [Fact]
    public async Task P5_a_not_migratable_note_is_listed_and_the_others_still_apply()
    {
        var report = await DryRun();
        var bad = report.Notes.Single(n => n.Id == "BAD");
        bad.Status.ShouldBe(NoteStatus.NotMigratable);
        bad.Reason.ShouldNotBeNullOrWhiteSpace();
        report.ToMarkdown().ShouldContain(bad.Reason!);
        var applied = await _runner.Apply(report, CancellationToken.None);
        applied.Written.ShouldBe(2);
        _transport.Text("BAD").ShouldBe(Lf(Fixtures.Unconvertible));
    }

    [Fact]
    public async Task P6_report_is_self_contained_after_a_json_round_trip()
    {
        var report = await DryRun();
        var back = MigrationReport.FromJson(report.ToJson())!;
        back.Notes.Select(n => (n.Id, n.Token, n.NewText)).ShouldBe(report.Notes.Select(n => (n.Id, n.Token, n.NewText)));
        var applied = await _runner.Apply(back, CancellationToken.None);
        applied.Written.ShouldBe(2);
    }

    [Fact]
    public async Task A1_apply_writes_exactly_the_listed_notes_with_the_reports_text()
    {
        var report = await DryRun();
        var untouched = new[] { "C1", "BAD", "T3", "root-counters" }.ToDictionary(id => id, id => _transport.Text(id));
        var applied = await _runner.Apply(report, CancellationToken.None);
        applied.Written.ShouldBe(2);
        foreach (var n in report.Notes.Where(n => n.Status == NoteStatus.Changed)) _transport.Text(n.Id).ShouldBe(n.NewText);
        foreach (var (id, text) in untouched) _transport.Text(id).ShouldBe(text);
    }

    [Fact]
    public async Task A2_a_note_changed_after_the_dry_run_is_stale_skipped_and_others_apply()
    {
        var report = await DryRun();
        var changedAfter = _transport.Text("T1") + "\nedited after the report\n";
        _transport.Put("T1", changedAfter);
        var applied = await _runner.Apply(report, CancellationToken.None);
        applied.Stale.ShouldBe(["T1"]);
        applied.Written.ShouldBe(1);
        _transport.Text("T1").ShouldBe(changedAfter);
        _transport.Text("S1").ShouldBe(report.Notes.Single(n => n.Id == "S1").NewText);
    }

    [Fact]
    public async Task A3_apply_makes_one_token_checked_write_per_changed_note_and_nothing_else()
    {
        var report = await DryRun();
        _transport.Calls.Clear();
        var applied = await _runner.Apply(report, CancellationToken.None);
        _transport.Calls.ShouldAllBe(c => c == "Write");
        _transport.Calls.Count.ShouldBe(2);
        _transport.Writes.Select(w => w.Id).Order().ShouldBe(["S1", "T1"]);
        foreach (var (id, token) in _transport.Writes) token.ShouldBe(report.Notes.Single(n => n.Id == id).Token);
        applied.WholesaleWrites.ShouldBe(0);
    }

    [Fact]
    public async Task A4_a_second_dry_run_after_apply_reports_nothing_changed()
    {
        await _runner.Apply(await DryRun(), CancellationToken.None);
        var second = await DryRun();
        second.Changed.ShouldBe(0);
    }

    [Fact]
    public async Task V1_verify_counts_decode_failures()
    {
        var bad = (await _runner.Verify(null, CancellationToken.None)).Value!;
        bad.DecodeFailures.Count.ShouldBeGreaterThan(0);
        bad.DecodeFailures.ShouldContain(f => f.StartsWith("BAD:"));

        File.Delete(Path.Combine(_dir, "BAD.md"));
        File.Delete(Path.Combine(_dir, "T3.md"));
        await _runner.Apply(await DryRun(), CancellationToken.None);
        var good = (await _runner.Verify(null, CancellationToken.None)).Value!;
        good.DecodeFailures.ShouldBeEmpty();
        good.TransitionsRemaining.ShouldBeEmpty();
    }
}
