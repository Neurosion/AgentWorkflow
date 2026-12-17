using Shouldly;
namespace AgentWorkflow.Stores.Tests;

public class ObsidianCommandResolverTests
{
    private const string PathExt = ".COM;.EXE;.BAT;.CMD";
    private static readonly string A = Path.Combine("C:", "a");
    private static readonly string B = Path.Combine("C:", "b");
    private static void Same(string actual, string expected) => actual.ToLowerInvariant().ShouldBe(expected.ToLowerInvariant());
    private static string P(string dir, string file) => Path.Combine(dir, file);

    private static ResolvedCommand Resolve(string command, string[] files, bool windows = true, string? pathExt = PathExt) =>
        ObsidianCommandResolver.Resolve(command, windows, $"{A};{B}", pathExt, f => files.Contains(f, StringComparer.OrdinalIgnoreCase));

    [Fact]
    public void ComBeforeExeInTheSameDirectory()
    {
        var r = Resolve("obsidian", [P(A, "obsidian.exe"), P(A, "obsidian.com")]);
        Same(r.FileName, P(A, "obsidian.com"));
        r.ExeOnly.ShouldBeFalse();
    }

    [Fact]
    public void EarlierPathDirectoryWins()
    {
        Same(Resolve("obsidian", [P(B, "obsidian.com"), P(A, "obsidian.cmd")]).FileName, P(A, "obsidian.cmd"));
    }

    [Fact]
    public void ExeWithSiblingComUsesTheCom()
    {
        Same(Resolve("obsidian", [P(B, "Obsidian.exe"), P(B, "Obsidian.com")]).FileName, P(B, "obsidian.com"));
    }

    [Fact]
    public void ExeOnlyIsLaunchedAndFlagged()
    {
        var r = Resolve("obsidian", [P(A, "Obsidian.exe")]);
        Same(r.FileName, P(A, "obsidian.exe"));
        r.ExeOnly.ShouldBeTrue();
    }

    [Fact]
    public void BareNameWithoutExtensionIsFound()
    {
        Same(Resolve("obsidian", [P(B, "obsidian")]).FileName, P(B, "obsidian"));
    }

    [Fact]
    public void MissingPathExtUsesTheDefaultOrder()
    {
        Same(Resolve("obsidian", [P(A, "obsidian.exe"), P(A, "obsidian.com")], pathExt: null).FileName, P(A, "obsidian.com"));
    }

    [Theory]
    [InlineData(@"C:\tools\obsidian")]
    [InlineData("./obsidian")]
    [InlineData(@"sub\obsidian.exe")]
    public void CommandWithDirectoryIsUnchanged(string command)
    {
        var r = Resolve(command, [P(A, "obsidian.com")]);
        Same(r.FileName, command);
        r.ExeOnly.ShouldBeFalse();
    }

    [Fact]
    public void NonWindowsIsUnchanged() =>
        Same(Resolve("obsidian", [P(A, "obsidian.com")], windows: false).FileName, "obsidian");

    [Fact]
    public void NotFoundFallsBackToTheGivenName()
    {
        var r = Resolve("obsidian", []);
        Same(r.FileName, "obsidian");
        r.ExeOnly.ShouldBeFalse();
    }

    [Fact]
    public void OtherExeIsNotFlagged() =>
        Resolve("mycli", [P(A, "mycli.exe")]).ExeOnly.ShouldBeFalse();
}
