using Shouldly;
namespace AgentWorkflow.Core.Tests;

public class RenameWindowTests
{
    private static readonly Rename Renamed = new("Old:Key", "New:Key", new PackageVersion(0, 1, 3, "0.1.3"));

    [Theory]
    [InlineData("0.1.3", RenameStatus.Honoured)]
    [InlineData("0.1.5", RenameStatus.Honoured)]
    [InlineData("0.1.99", RenameStatus.Honoured)]
    [InlineData("0.2.0", RenameStatus.Retired)]
    [InlineData("1.0.0", RenameStatus.Retired)]
    [InlineData("1.1.3", RenameStatus.Retired)]
    [InlineData("0.2.0-beta.1", RenameStatus.Retired)]
    public void Window_runs_to_the_end_of_the_renaming_minor(string running, RenameStatus expected)
    {
        var version = PackageVersion.Parse(running).Value!;

        RenameWindow.Of(Renamed, version).ShouldBe(expected);
    }
}
