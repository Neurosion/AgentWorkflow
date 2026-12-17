using Shouldly;
namespace AgentWorkflow.Core.Tests;

public class PackageVersionTests
{
    [Theory]
    [InlineData("0.1.5+abc123", 0, 1, 5, "0.1.5")]
    [InlineData("1.2.3-beta.4", 1, 2, 3, "1.2.3-beta.4")]
    [InlineData("2.0.0", 2, 0, 0, "2.0.0")]
    public void Informational_versions_parse_and_drop_metadata(string text, int major, int minor, int patch, string kept)
    {
        var result = PackageVersion.Parse(text);

        result.IsOk.ShouldBeTrue();
        result.Value.ShouldBe(new PackageVersion(major, minor, patch, kept));
    }

    [Theory]
    [InlineData("")]
    [InlineData("x.y")]
    [InlineData("1.2")]
    [InlineData("99999999999.0.0")]
    public void Unparsable_text_fails(string text) => PackageVersion.Parse(text).IsOk.ShouldBeFalse();

    [Fact]
    public void Running_is_never_null() => PackageVersion.Running.ShouldNotBeNull();

    [Fact]
    public void Same_minor_ignores_patch_and_compares_major() =>
        new PackageVersion(0, 1, 3, "0.1.3").SameMinor(new PackageVersion(0, 1, 9, "0.1.9")).ShouldBeTrue();
}
