using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

public class ScopeHookGuideTests
{
    [Fact]
    public void User_guide_troubleshooting_has_windows_scope_guard_row()
    {
        var section = Troubleshooting("docs");
        var table = Table(section);

        table.Length.ShouldBe(5, "a header, a separator and the three scope guard rows");
        table[0].ShouldBe("| Symptom | Cause | Fix |");

        ShouldHold(table[2], "On Windows the file-scope guard does not block edits", "`aw.cmd`", "no PATHEXT", "re-run `aw setup`", "`samples/claude-code/settings.json`");
        ShouldHold(table[3], "PowerShell", "does not parse", "Git for Windows");
        ShouldHold(table[4], "hook `timeout`", "lets the edit through", "`Hook:Timeout`");

        section.ShouldContain("`.claude/settings.local.json`: replace a hook entry there by hand");
    }

    [Fact]
    public void Plugin_user_guide_copy_holds_same_table() =>
        Troubleshooting("samples/claude-code/plugin/docs").ShouldBe(Troubleshooting("docs"));

    private static string Troubleshooting(string folder)
    {
        var text = File.ReadAllText(Path.Combine(SourceTree.Root, folder, "user-guide.md")).ReplaceLineEndings("\n");
        var section = text.Split("\n## ").Single(s => s.StartsWith("Troubleshooting\n", StringComparison.Ordinal));
        return section;
    }

    private static string[] Table(string section) => [.. section.Split('\n').Where(l => l.StartsWith('|'))];

    private static void ShouldHold(string row, params string[] phrases)
    {
        foreach (var phrase in phrases)
        {
            row.ShouldContain(phrase);
        }
    }
}
