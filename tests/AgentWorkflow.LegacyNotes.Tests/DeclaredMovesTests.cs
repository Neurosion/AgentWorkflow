using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.LegacyNotes;
using Shouldly;
using Xunit;

namespace AgentWorkflow.LegacyNotes.Tests;

// A workflow that declares the moves of the fixtures: task backlog to in-review (dev), in-review to done (code-reviewer), a claim,
// and a story state with two triggers for the same move.
internal static class MovesWorkflow
{
    private const string Yaml = """
        roles: [dev, code-reviewer, human]
        label: title
        parts:
          title: {type: string}
          criteria:
            title: Acceptance Criteria
            type: array
            items:
              type: object
              additionalProperties: false
              required: [id, text]
              properties: {id: {type: string, pattern: "^AC[1-9][0-9]*$"}, text: {type: string, pattern: "\\S"}}
            aw-key: id
            aw-mint: {key: id, prefix: AC, shorthand: text}
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  finish: {roles: human, to: cancelled}
                  finish-light: {roles: human, to: cancelled}
              cancelled: {}
          finding:
            initial: open
            states:
              open:
                actions:
                  cancelled: {roles: human, to: gone}
                  wont-fix: {roles: human, to: gone}
              gone: {}
          question:
            initial: open
            states:
              open:
                actions:
                  ask: {roles: dev, to: parked}
                  escalated: {roles: dev, to: parked}
              parked: {}
          task:
            initial: backlog
            states:
              backlog:
                actions:
                  claim: {roles: dev, lease: PT2H}
                  submitted: {roles: dev, to: in-review, if: {lease-claimed-by: true}, do: [lease-release]}
              in-review:
                actions:
                  approve: {roles: code-reviewer, to: done}
              done: {}
        """;

    public static (NoteCodec Codec, DeclaredMoves Moves) Create()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("aw-legacy-moves").FullName, "workflow.yaml");
        File.WriteAllText(path, Yaml);
        var loaded = EngineWorld.Load(path);
        if (!loaded.IsOk) throw new InvalidOperationException(loaded.Violation!.Message);
        return (new NoteCodec(PartLayout.Of(loaded.Value!.Parts ?? PartSet.Empty)), DeclaredMoves.Of(loaded.Value.Actions));
    }
}

// The migrator names each log entry's trigger from the workflow's declared moves, and a re-run converts the `legacy` entries an earlier run left.
public sealed class DeclaredMovesTests : IDisposable
{
    private readonly NoteCodec _codec;
    private readonly LegacyNoteMigrator _migrator;
    private readonly LegacyNoteMigrator _plain;
    private readonly string _dir = Directory.CreateTempSubdirectory("aw-legacy-moves-notes").FullName;

    public DeclaredMovesTests()
    {
        var (codec, moves) = MovesWorkflow.Create();
        _codec = codec;
        _migrator = new LegacyNoteMigrator(codec, moves);
        _plain = new LegacyNoteMigrator(codec);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private static string Lf(string s) => s.Replace("\r\n", "\n");

    private static Migrated Changed(MigrationResult r) => r.ShouldBeOfType<Migrated>();

    private static IReadOnlyList<LogEntry> Log(NoteCodec codec, string id, string text) =>
        TransitionLog.Decode(codec.Read(id, text).Value!.Fields["log"]).Value!.Entries;

    // The note as the first run left it: the transitions rebuilt with the placeholder trigger.
    private string LeftByFirstRun(string id, string text) => Changed(_plain.Migrate(id, text)).NewText;

    [Fact]
    public void D1_each_transition_takes_the_trigger_declared_for_its_type_from_to_and_role()
    {
        var m = Changed(_migrator.Migrate("T1", Lf(Fixtures.LegacyTask)));
        Log(_codec, "T1", m.NewText).Select(e => e.Action).ShouldBe(["task:backlog/submitted", "task:in-review/approve"]);
        m.NewText.ShouldNotContain("/legacy");
        m.ChecksParent.ShouldBeTrue();
    }

    [Fact]
    public void D2_an_uncounted_self_loop_is_a_claim()
    {
        var text = Lf(Fixtures.LegacyTask).Replace("to: in-review\n    role: dev", "to: backlog\n    role: dev");
        var log = Log(_codec, "T1", Changed(_migrator.Migrate("T1", text)).NewText);
        log[0].Action.ShouldBe("task:backlog/claim");
        log[0].Counted.ShouldBeFalse();
    }

    [Fact]
    public void D3_an_undeclared_move_leaves_the_note_untouched_and_names_the_move()
    {
        var r = _migrator.Migrate("S1", Lf(Fixtures.ProseStory)).ShouldBeOfType<NotMigratable>();
        r.Reason.ShouldBe("Item 'S1': no declared move: story architected to cancelled as human");
        r.Blocks.ShouldBeTrue();
    }

    [Fact]
    public void D4_two_declared_triggers_for_one_move_is_not_migratable_and_names_both()
    {
        var text = Lf(Fixtures.ProseStory).Replace("architected", "open");
        var r = _migrator.Migrate("S1", text).ShouldBeOfType<NotMigratable>();
        r.Reason.ShouldBe("Item 'S1': several declared moves (finish, finish-light): story open to cancelled as human");
    }

    [Fact]
    public void D5_a_rerun_converts_the_legacy_entries_a_first_run_left()
    {
        var left = LeftByFirstRun("T1", Lf(Fixtures.LegacyTask));
        Log(_codec, "T1", left).Select(e => e.Action).ShouldBe(["task:backlog/legacy", "task:in-review/legacy"]);

        var m = Changed(_migrator.Migrate("T1", left));
        var log = Log(_codec, "T1", m.NewText);
        log.Select(e => e.Action).ShouldBe(["task:backlog/submitted", "task:in-review/approve"]);
        log.Select(e => e.At).ShouldBe(Log(_codec, "T1", left).Select(e => e.At));
        m.LogEntries.ShouldBe(2);
        m.ChecksParent.ShouldBeFalse();
        m.Changes.ShouldContain(c => c.Kind == "log-moves-resolved");
        m.NewText.Replace("/submitted", "/legacy").Replace("/approve", "/legacy").ShouldBe(left);
    }

    [Fact]
    public void D6_a_rerun_is_idempotent()
    {
        var once = Changed(_migrator.Migrate("T1", LeftByFirstRun("T1", Lf(Fixtures.LegacyTask)))).NewText;
        _migrator.Migrate("T1", once).ShouldBeOfType<Unchanged>();
        Changed(_migrator.Migrate("T1", Lf(Fixtures.LegacyTask))).NewText.ShouldBe(once);
    }

    [Fact]
    public void D7_a_rerun_leaves_a_note_with_an_undeclared_legacy_entry_untouched_and_does_not_block_its_children()
    {
        var left = LeftByFirstRun("S1", Lf(Fixtures.ProseStory));
        var r = _migrator.Migrate("S1", left).ShouldBeOfType<NotMigratable>();
        r.Reason.ShouldContain("no declared move: story architected to cancelled as human");
        r.Blocks.ShouldBeFalse();
    }

    [Fact]
    public async Task D8_a_run_converts_legacy_entries_once_and_a_second_run_changes_nothing()
    {
        var transport = new FolderTransport(_dir);
        var (codec, moves) = MovesWorkflow.Create();
        var runner = new MigrationRunner(transport, codec, "work-items", moves);
        transport.Put("S1", LeftByFirstRun("S1", Lf(Fixtures.ProseStory)));
        transport.Put("T1", LeftByFirstRun("T1", Lf(Fixtures.LegacyTask)));
        transport.Put("C1", Lf(Fixtures.CurrentTask));
        var untouched = transport.Text("S1");

        var first = (await runner.DryRun(DateTimeOffset.UnixEpoch, CancellationToken.None)).Value!;
        first.Notes.Single(n => n.Id == "T1").Status.ShouldBe(NoteStatus.Changed);
        first.Notes.Single(n => n.Id == "S1").Status.ShouldBe(NoteStatus.NotMigratable);
        first.Notes.Single(n => n.Id == "C1").Status.ShouldBe(NoteStatus.Unchanged);
        var applied = await runner.Apply(first, CancellationToken.None);
        applied.Written.ShouldBe(1);
        transport.Text("S1").ShouldBe(untouched);
        Log(codec, "T1", transport.Text("T1")).Select(e => e.Action).ShouldBe(["task:backlog/submitted", "task:in-review/approve"]);

        var before = transport.Checksums();
        var second = (await runner.DryRun(DateTimeOffset.UnixEpoch, CancellationToken.None)).Value!;
        second.Changed.ShouldBe(0);
        (await runner.Apply(second, CancellationToken.None)).Written.ShouldBe(0);
        transport.Checksums().ShouldBe(before);

        var verify = (await runner.Verify(first, CancellationToken.None)).Value!;
        verify.LogCountMismatches.ShouldBeEmpty();
    }

    [Fact]
    public async Task D9_a_child_of_a_parent_with_an_undeclared_entry_still_converts()
    {
        var transport = new FolderTransport(_dir);
        var (codec, moves) = MovesWorkflow.Create();
        var runner = new MigrationRunner(transport, codec, "work-items", moves);
        transport.Put("S1", LeftByFirstRun("S1", Lf(Fixtures.ProseStory)));
        transport.Put("T1", LeftByFirstRun("T1", Lf(Fixtures.LegacyTask)));

        var report = (await runner.DryRun(DateTimeOffset.UnixEpoch, CancellationToken.None)).Value!;
        report.Notes.Single(n => n.Id == "S1").Status.ShouldBe(NoteStatus.NotMigratable);
        report.Notes.Single(n => n.Id == "T1").Status.ShouldBe(NoteStatus.Changed);
    }

    private static string Small(string type, string from, string to, string role) => $"""
        ---
        type: {type}
        state: done
        title: t
        transitions:
          - from: {from}
            to: {to}
            role: {role}
            actor: act
            at: 2026-10-04T06:16:56.8140495Z
        ---
        body
        """;

    [Theory]
    [InlineData("question", "open", "parked", "dev", "ask")]
    [InlineData("finding", "open", "gone", "human", "cancelled")]
    public void D10_a_tie_prefers_ask_over_escalated_and_cancelled_over_wont_fix(string type, string from, string to, string role, string trigger)
    {
        var m = Changed(_migrator.Migrate("X1", Small(type, from, to, role)));
        Log(_codec, "X1", m.NewText).Single().Action.ShouldBe($"{type}:{from}/{trigger}");
    }

    [Fact]
    public void D11_a_move_made_by_a_role_the_workflow_does_not_list_takes_the_trigger_declared_for_the_same_from_and_to()
    {
        var m = Changed(_migrator.Migrate("X1", Small("task", "backlog", "in-review", "human")));
        Log(_codec, "X1", m.NewText).Single().Action.ShouldBe("task:backlog/submitted");
        var r = _migrator.Migrate("X1", Small("task", "backlog", "done", "human")).ShouldBeOfType<NotMigratable>();
        r.Reason.ShouldBe("Item 'X1': no declared move: task backlog to done as human");
    }
}
