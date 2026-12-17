using AgentWorkflow.Cli;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

// The PATH check for `aw` follows how the OS launches a command.
public sealed class CommandOnPathTests
{
    private static string Dir(params string[] files)
    {
        var dir = Directory.CreateTempSubdirectory("aw-path").FullName;
        foreach (var file in files)
        {
            File.WriteAllText(Path.Combine(dir, file), "");
        }

        return dir;
    }

    [Fact]
    public void On_windows_an_extensionless_file_does_not_count()
    {
        CommandOnPath.Exists("aw", Dir("aw"), ".COM;.EXE;.BAT;.CMD", windows: true).ShouldBeFalse();
    }

    [Fact]
    public void On_windows_a_pathext_extension_counts()
    {
        CommandOnPath.Exists("aw", Dir("aw.exe"), ".COM;.EXE;.BAT;.CMD", windows: true).ShouldBeTrue();
    }

    [Fact]
    public void On_windows_pathext_matching_ignores_case_both_ways()
    {
        CommandOnPath.Exists("aw", Dir("aw.exe"), ".COM;.EXE", windows: true).ShouldBeTrue();
        CommandOnPath.Exists("aw", Dir("AW.EXE"), ".com;.exe", windows: true).ShouldBeTrue();
    }

    [Fact]
    public void A_missing_path_directory_is_not_found_and_does_not_throw() =>
        CommandOnPath.Exists("aw", Path.Combine(Dir(), "gone"), ".EXE", windows: true).ShouldBeFalse();

    [Fact]
    public void On_windows_an_extension_outside_pathext_does_not_count()
    {
        CommandOnPath.Exists("aw", Dir("aw.txt"), null, windows: true).ShouldBeFalse();
    }

    [Fact]
    public void Off_windows_an_extensionless_file_counts()
    {
        CommandOnPath.Exists("aw", Dir("aw"), null, windows: false).ShouldBeTrue();
    }

    [Theory]
    [InlineData("aw")]
    [InlineData("aw.exe")]
    [InlineData("aw.cmd")]
    public void ExistsInHookShell_windows_finds_aw_aw_exe_aw_cmd(string file)
    {
        CommandOnPath.ExistsInHookShell("aw", Dir(file), windows: true).ShouldBeTrue();
    }

    [Theory]
    [InlineData("aw.cmd", false)]
    [InlineData("aw", true)]
    public void ExistsInHookShell_non_windows_matches_Exists(string file, bool expected)
    {
        var dir = Dir(file);

        CommandOnPath.ExistsInHookShell("aw", dir, windows: false).ShouldBe(expected);
        CommandOnPath.Exists("aw", dir, null, windows: false).ShouldBe(expected);
    }

    [Theory]
    [InlineData("aw.bat")]
    [InlineData("aw.ps1")]
    [InlineData("aw.com")]
    public void ExistsInHookShell_windows_ignores_PATHEXT(string file)
    {
        var before = Environment.GetEnvironmentVariable("PATHEXT");
        // Only appended to, so processes other tests start meanwhile still resolve what they did.
        Environment.SetEnvironmentVariable("PATHEXT", $"{before ?? ".COM;.EXE;.BAT;.CMD"};.PS1");
        try
        {
            CommandOnPath.ExistsInHookShell("aw", Dir(file), windows: true).ShouldBeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATHEXT", before);
        }
    }

    [Fact]
    public void ExistsInHookShell_handles_bad_PATH()
    {
        var spaced = Path.Combine(Dir(), "x y");
        Directory.CreateDirectory(spaced);
        File.WriteAllText(Path.Combine(spaced, "aw.cmd"), "");
        var folderNamedAw = Dir();
        Directory.CreateDirectory(Path.Combine(folderNamedAw, "aw.cmd"));

        CommandOnPath.ExistsInHookShell("aw", null, windows: true).ShouldBeFalse();
        CommandOnPath.ExistsInHookShell("aw", "", windows: true).ShouldBeFalse();
        CommandOnPath.ExistsInHookShell("aw", new string(Path.PathSeparator, 2), windows: true).ShouldBeFalse();
        CommandOnPath.ExistsInHookShell("aw", $"\"{spaced}\"", windows: true).ShouldBeTrue();
        CommandOnPath.ExistsInHookShell("aw", Path.Combine(spaced, "gone"), windows: true).ShouldBeFalse();
        CommandOnPath.ExistsInHookShell("aw", folderNamedAw, windows: true).ShouldBeFalse();
    }
}
