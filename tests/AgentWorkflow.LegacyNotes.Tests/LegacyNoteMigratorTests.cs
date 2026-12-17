using AgentWorkflow.Core.Contracts;
using AgentWorkflow.LegacyNotes;
using Shouldly;
using Xunit;

namespace AgentWorkflow.LegacyNotes.Tests;

public sealed class LegacyNoteMigratorTests
{
    private readonly NoteCodec _codec = TestLayout.Codec();
    private readonly LegacyNoteMigrator _migrator;

    public LegacyNoteMigratorTests() => _migrator = new LegacyNoteMigrator(_codec);

    private Migrated Migrate(string id, string text) => _migrator.Migrate(id, text).ShouldBeOfType<Migrated>();

    private static string Lf(string s) => s.Replace("\r\n", "\n");

    [Fact]
    public void M1_each_transition_becomes_one_log_entry()
    {
        var m = Migrate("T1", Lf(Fixtures.LegacyTask));
        m.LogEntries.ShouldBe(2);
        m.NewText.ShouldContain("task:backlog/legacy");
        m.NewText.ShouldContain("task:in-review/legacy");
        m.NewText.ShouldContain("actor: dev");
        m.NewText.ShouldContain("actor-name: us018-dev");
        m.NewText.ShouldContain("at: 1791073613153");
        m.NewText.ShouldNotContain("transitions:");
        m.NewText.ShouldNotContain("counted: false");
        LegacyNames.Action("task", "backlog").ShouldEndWith("/" + LegacyNames.Trigger);
    }

    [Fact]
    public void M2_depends_on_becomes_links()
    {
        var m = Migrate("T1", Lf(Fixtures.LegacyTask));
        m.NewText.ShouldNotContain("depends-on:\n  - \"[[T0]]\"");
        var item = _codec.Read("T1", m.NewText).Value!;
        var links = item.Fields[Relations.Key]!.ShouldBeAssignableTo<IReadOnlyDictionary<string, object?>>();
        ((IEnumerable<object?>)links["depends-on"]!).Cast<string>().ShouldBe(["T0"]);
    }

    [Fact]
    public void M3_origin_becomes_origin_op_and_empty_keys_drop()
    {
        var m = Migrate("T1", Lf(Fixtures.LegacyTask));
        m.NewText.ShouldContain("origin-op: \"fee7bbfada6341479700f33335f75e71:T1\"");
        m.NewText.ShouldNotContain("lease:");
        m.NewText.ShouldNotContain("next-child");
        m.NewText.ShouldNotContain("origin:");
        m.Changes.Select(c => c.Kind).ShouldContain("origin-to-origin-op");
        m.Changes.Select(c => c.Kind).ShouldContain("lease-dropped");
        m.Changes.Select(c => c.Kind).ShouldContain("next-child-dropped");
    }

    [Fact]
    public void M4_listed_extras_dropped_and_other_keys_kept()
    {
        var m = Migrate("T1", Lf(Fixtures.LegacyTask));
        m.Changes.Single(c => c.Kind == "transition-keys-dropped").Before.ShouldBe("cause");
        m.NewText.ShouldContain("activities:");
        m.NewText.ShouldContain("assignee: code-reviewer");
        var extra = Migrate("T1", Lf(Fixtures.LegacyTask).Replace("assignee: code-reviewer", "assignee: code-reviewer\nmade-up-key: kept"));
        extra.NewText.ShouldContain("made-up-key: kept");
    }

    [Fact]
    public void M1b_a_transition_that_keeps_its_state_is_not_counted()
    {
        var text = Lf(Fixtures.LegacyTask).Replace("to: in-review\n    role: dev", "to: backlog\n    role: dev");
        var m = Migrate("T1", text);
        m.NewText.ShouldContain("counted: false");
        m.NewText.ShouldContain("counted: true");
    }

    [Fact]
    public void M5_output_decodes()
    {
        var m = Migrate("T1", Lf(Fixtures.LegacyTask));
        _codec.Read("T1", m.NewText).IsOk.ShouldBeTrue();
        m.NewText.ShouldContain("body text");
        // codec-exact: rendering the decoded image again gives the same bytes
        _codec.Render("T1", m.NewText, _codec.Read("T1", m.NewText).Value!).Value.ShouldBe(m.NewText);
    }

    [Fact]
    public void M6_prose_in_a_list_section_becomes_entries_verbatim()
    {
        var m = Migrate("S1", Lf(Fixtures.ProseStory));
        m.Changes.Select(c => c.Kind).ShouldContain("prose-to-list");
        m.NewText.ShouldContain("AC7: kept as written");
        m.NewText.ShouldContain("(carried over from WI-075, unchanged in substance");
        m.NewText.ShouldContain("kept");
        _codec.Read("S1", m.NewText).IsOk.ShouldBeTrue();
    }

    [Fact]
    public void M7_unconvertible_note_is_left_alone()
    {
        var text = Lf(Fixtures.Unconvertible);
        var r = _migrator.Migrate("X", text).ShouldBeOfType<NotMigratable>();
        r.Reason.ShouldBe(_codec.Read("X", text).Violation!.Message);
    }

    [Fact]
    public void M9_current_note_and_migrated_output_are_unchanged()
    {
        _migrator.Migrate("C1", Lf(Fixtures.CurrentTask)).ShouldBeOfType<Unchanged>();
        var m = Migrate("T1", Lf(Fixtures.LegacyTask));
        _migrator.Migrate("T1", m.NewText).ShouldBeOfType<Unchanged>();
    }

    // Legacy note plus a `log` the live server appended before the note was migrated.
    private static string Both(string logAt, string from = "done", string to = "in-review", string role = "dev")
    {
        var text = Lf(Fixtures.LegacyTask);
        var log = string.Join("\n", "log:", $"  - action: task:{from}/reopen", $"    from: {from}", $"    to: {to}", $"    actor: {role}", $"    at: {logAt}", "    counted: true", "");
        return text.Replace("transitions:\n", log + "transitions:\n");
    }

    [Fact]
    public void M10_both_formats_merge_legacy_entries_ahead_of_log()
    {
        var m = Migrate("T1", Both("1791080000000"));
        m.LogEntries.ShouldBe(3);
        m.NewText.ShouldNotContain("transitions:");
        var log = TransitionLog.Decode(_codec.Read("T1", m.NewText).Value!.Fields["log"]).Value!.Entries;
        log.Select(e => e.At).ShouldBe([1791073613153L, 1791073724528L, 1791080000000L]);
        log.Select(e => e.To).ShouldBe(["in-review", "done", "in-review"]);
        log[2].Action.ShouldBe("task:done/reopen");
        m.Changes.ShouldContain(c => c.Kind == "transitions-to-log" && c.Before == "2 transitions" && c.After == "3 log entries");
    }

    [Fact]
    public void M11_merged_output_is_unchanged_on_a_second_pass()
    {
        var m = Migrate("T1", Both("1791080000000"));
        _migrator.Migrate("T1", m.NewText).ShouldBeOfType<Unchanged>();
    }

    [Fact]
    public void M12_a_log_entry_older_than_the_legacy_history_is_an_overlap()
    {
        var r = _migrator.Migrate("T1", Both("1791073700000")).ShouldBeOfType<NotMigratable>();
        r.Reason.ShouldContain("overlap");
    }

    [Fact]
    public void M13_a_log_entry_repeating_a_legacy_move_is_an_overlap()
    {
        var r = _migrator.Migrate("T1", Both("1791073724528", "in-review", "done", "code-reviewer")).ShouldBeOfType<NotMigratable>();
        r.Reason.ShouldContain("duplicate move in-review to done");
    }

    [Fact]
    public void M14_both_formats_with_an_undecodable_log_is_not_migratable()
    {
        var text = Lf(Fixtures.LegacyTask).Replace("transitions:" + "\n", "log: nope" + "\n" + "transitions:" + "\n");
        var r = _migrator.Migrate("T1", text).ShouldBeOfType<NotMigratable>();
        r.Reason.ShouldContain("does not decode");
    }
}
