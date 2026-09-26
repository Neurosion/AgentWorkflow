using AgentWorkflow.Infrastructure.Scoping;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Scoping;

public class GlobMatcherTests
{
    private readonly GlobMatcher _matcher = new();

    [Theory]
    [InlineData("src/A/**", "src/A/x.cs", true)]
    [InlineData("src/A/**", "src/A/deep/x.cs", true)]
    [InlineData("src/A/**", "src/B/x.cs", false)]
    [InlineData("*.md", "README.md", true)]
    [InlineData("*.md", "docs/README.md", false)]
    [InlineData("**/FileScope/**", "tests/Domain/FileScope/x.cs", true)]
    [InlineData("M/Program.cs", "M/Program.cs", true)]
    [InlineData("src/a/**", "src/A/x.cs", false)]
    [InlineData("M/Program.cs", "M/program.cs", false)]
    public void Matches_ordinal_case_sensitive(string glob, string path, bool expected)
    {
        _matcher.IsMatch([glob], path).ShouldBe(expected);
    }

    [Fact]
    public void Any_glob_matches()
    {
        _matcher.IsMatch(["a/**", "b/**"], "b/x").ShouldBeTrue();
        _matcher.IsMatch([], "b/x").ShouldBeFalse();
    }
}
