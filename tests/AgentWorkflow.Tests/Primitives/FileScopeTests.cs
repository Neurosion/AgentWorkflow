using FileScope = AgentWorkflow.Application.Primitives.FileScope;
using AgentWorkflow.Core.Contracts;
using Shouldly;

namespace AgentWorkflow.Tests.Primitives;

public class FileScopeTests
{
    [Theory]
    [InlineData("src/AgentWorkflow.Core/Contracts/**")]
    [InlineData("samples/*.yaml")]
    [InlineData("M/Program.cs")]
    [InlineData("**/FileScope/**")]
    [InlineData("a..b/*.cs")]
    public void Accepts_repo_relative_glob(string glob)
    {
        var scope = FileScope.Create([glob]).ShouldBeOfType<Outcome<FileScope>.Ok>().Value;

        scope.Globs.ShouldBe([glob]);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("/x")]
    [InlineData("\\x")]
    [InlineData("C:\\x")]
    [InlineData("C:/x")]
    [InlineData("C:x")]
    [InlineData("\\\\srv\\s\\x")]
    [InlineData("..")]
    [InlineData("../x")]
    [InlineData("a/../x")]
    [InlineData("a\\..\\x")]
    [InlineData("a/..")]
    public void Rejects_empty_rooted_or_parent_glob(string glob)
    {
        var violation = FileScope.Create(["ok/**", glob])
            .ShouldBeOfType<Outcome<FileScope>.Failed>().Violations.ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.Rejected);
        violation.Target.ShouldBe(glob);
        Should.Throw<ArgumentException>(() => new FileScope([glob]));
    }

    [Fact]
    public void Rejects_null_glob()
    {
        FileScope.Create([null!]).ShouldBeOfType<Outcome<FileScope>.Failed>();
    }

    [Fact]
    public void Reports_every_bad_glob()
    {
        FileScope.Create(["", "/x", "ok", "../y"])
            .ShouldBeOfType<Outcome<FileScope>.Failed>()
            .Violations.Select(v => v.Target).ShouldBe(["", "/x", "../y"]);
    }

    [Fact]
    public void Empty_list_allowed()
    {
        var scope = FileScope.Create([]).ShouldBeOfType<Outcome<FileScope>.Ok>().Value;

        scope.IsEmpty.ShouldBeTrue();
        scope.ShouldBe(FileScope.Empty);
    }

    [Fact]
    public void Equality_is_by_glob_sequence()
    {
        new FileScope(["a/**", "b/**"]).ShouldBe(new FileScope(["a/**", "b/**"]));
        new FileScope(["a/**", "b/**"]).GetHashCode().ShouldBe(new FileScope(["a/**", "b/**"]).GetHashCode());
        new FileScope(["a/**"]).ShouldNotBe(new FileScope(["A/**"]));
    }

    [Fact]
    public void Does_not_alias_callers_list()
    {
        var globs = new List<string> { "a/**" };
        var scope = new FileScope(globs);

        globs.Add("b/**");

        scope.Globs.Count.ShouldBe(1);
    }
}
