using AgentWorkflow.LegacyNotes;
using Shouldly;
using Xunit;

namespace AgentWorkflow.LegacyNotes.Tests;

// M8: a note to be changed whose parent note is absent or not migratable is left as it is, and names that parent.
public sealed class ParentBlockingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aw-legacy-notes").FullName;
    private readonly FolderTransport _transport;
    private readonly MigrationRunner _runner;

    public ParentBlockingTests()
    {
        _transport = new FolderTransport(_dir);
        _runner = new MigrationRunner(_transport, TestLayout.Codec(), "work-items");
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private static string Lf(string s) => s.Replace("\r\n", "\n");

    private static string Child(string parent) => Lf(Fixtures.LegacyTask).Replace("parent: \"[[S1]]\"", $"parent: \"[[{parent}]]\"");

    private async Task<MigrationReport> DryRun() => (await _runner.DryRun(DateTimeOffset.UnixEpoch, CancellationToken.None)).Value!;

    [Fact]
    public async Task M8_child_of_an_absent_parent_is_not_migratable_and_names_it()
    {
        _transport.Put("T1", Child("GONE"));
        var report = await DryRun();
        var t1 = report.Notes.Single(n => n.Id == "T1");
        t1.Status.ShouldBe(NoteStatus.NotMigratable);
        t1.Reason.ShouldBe("parent 'GONE' is absent");
        t1.NewText.ShouldBeNull();
        report.Orphans.Single().ParentStatus.ShouldBe("absent");
    }

    [Fact]
    public async Task M8_child_of_a_not_migratable_parent_is_blocked()
    {
        _transport.Put("S1", Lf(Fixtures.Unconvertible));
        _transport.Put("T1", Child("S1"));
        var report = await DryRun();
        report.Notes.Single(n => n.Id == "S1").Status.ShouldBe(NoteStatus.NotMigratable);
        var t1 = report.Notes.Single(n => n.Id == "T1");
        t1.Status.ShouldBe(NoteStatus.NotMigratable);
        t1.Reason.ShouldBe("parent 'S1' is not migratable");
        report.Orphans.Single().ParentStatus.ShouldBe("not-migratable");
    }

    [Fact]
    public async Task M8_a_chain_of_two_below_a_not_migratable_parent_is_blocked()
    {
        _transport.Put("S1", Lf(Fixtures.Unconvertible));
        _transport.Put("T1", Child("S1"));
        _transport.Put("T2", Child("T1"));
        var report = await DryRun();
        report.Notes.Single(n => n.Id == "T1").Status.ShouldBe(NoteStatus.NotMigratable);
        var t2 = report.Notes.Single(n => n.Id == "T2");
        t2.Status.ShouldBe(NoteStatus.NotMigratable);
        t2.Reason.ShouldBe("parent 'T1' is not migratable");
        report.Changed.ShouldBe(0);
    }

    [Fact]
    public async Task M8_a_blocked_note_is_never_written_and_its_parent_never_cleared()
    {
        var before = Child("GONE");
        _transport.Put("T1", before);
        _transport.Put("T2", Child("T1"));
        var report = await DryRun();
        var applied = await _runner.Apply(report, CancellationToken.None);
        applied.Written.ShouldBe(0);
        _transport.Calls.ShouldNotContain("Write");
        _transport.Text("T1").ShouldBe(before);
        _transport.Text("T1").ShouldContain("parent: \"[[GONE]]\"");
    }

    [Fact]
    public async Task M8_a_child_of_a_migratable_parent_still_migrates()
    {
        _transport.Put("S1", Lf(Fixtures.ProseStory));
        _transport.Put("T1", Child("S1"));
        var report = await DryRun();
        report.Notes.Single(n => n.Id == "S1").Status.ShouldBe(NoteStatus.Changed);
        report.Notes.Single(n => n.Id == "T1").Status.ShouldBe(NoteStatus.Changed);
    }
}
