using AgentWorkflow.Cli;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

public sealed class VersionCommandTests
{
    [Theory]
    [InlineData("1.2.3+abc123.sha", "1.2.3")]
    [InlineData("1.2.3-beta.4+meta", "1.2.3-beta.4")]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("1.2.3+", "1.2.3")]
    [InlineData(null, "unknown")]
    [InlineData("", "unknown")]
    public void Build_metadata_after_the_plus_is_dropped(string? raw, string expected) => VersionCommand.Format(raw).ShouldBe(expected);

    [Fact]
    public void The_current_version_has_no_build_metadata_and_is_not_empty()
    {
        var version = VersionCommand.Current();

        version.ShouldNotBeNullOrWhiteSpace();
        version.ShouldNotContain('+');
    }

    [Fact]
    public void Run_prints_the_version_alone_and_exits_0()
    {
        var stdout = new StringWriter();

        VersionCommand.Run(stdout).ShouldBe(0);

        stdout.ToString().ShouldBe(VersionCommand.Current() + Environment.NewLine);
    }

    [Theory]
    [InlineData(new[] { "--version" }, true)]
    [InlineData(new[] { "version" }, false)]
    [InlineData(new[] { "--version", "x" }, false)]
    [InlineData(new string[0], false)]
    public void Only_the_bare_flag_matches(string[] args, bool expected) => VersionCommand.Matches(args).ShouldBe(expected);
}
