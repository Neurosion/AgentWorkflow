using AgentWorkflow.Mcp.Composition;
using Shouldly;
using AgentWorkflow.Application.Security;

namespace AgentWorkflow.Tests.Mcp.Composition;

// Key file names derived from a project folder are always safe, distinct and portable.
public sealed class SigningKeyNamesTests
{
    private static string Root => Path.GetTempPath();

    [Theory]
    [InlineData("MyProject", "myproject")]
    [InlineData("my project!", "my-project")]
    [InlineData("v1.2_x", "v1.2_x")]
    public void An_ascii_folder_becomes_a_lowercase_slug(string folder, string expected) =>
        SigningKeys.NameFromFolder(Path.Combine(Root, folder)).ShouldBe(expected);

    [Theory]
    [InlineData("con")]
    [InlineData("NUL")]
    [InlineData("aux")]
    [InlineData("prn")]
    [InlineData("com1")]
    [InlineData("lpt9")]
    [InlineData("con.txt")]
    [InlineData("com0")]
    [InlineData("lpt0")]
    public void A_windows_reserved_name_is_prefixed(string folder) =>
        SigningKeys.NameFromFolder(Path.Combine(Root, folder)).ShouldStartWith("key-");

    [Theory]
    [InlineData("con")]
    [InlineData("con .txt")]
    [InlineData("COM0")]
    [InlineData("lpt0.log")]
    [InlineData("com¹")]
    [InlineData("COM².txt")]
    [InlineData("lpt³")]
    public void NameProblem_refuses_reserved_device_names_including_superscripts_and_a_space_before_the_dot(string name) =>
        SigningKeys.NameProblem(name).ShouldNotBeNull().ShouldContain("reserved");

    [Fact]
    public void A_name_that_only_starts_like_a_reserved_name_is_left_alone() =>
        SigningKeys.NameFromFolder(Path.Combine(Root, "console")).ShouldBe("console");

    [Fact]
    public void Non_ascii_folders_get_a_hash_of_their_full_path_so_they_do_not_share_a_name()
    {
        var first = SigningKeys.NameFromFolder(Path.Combine(Root, "a", "プロジェクト"));
        var second = SigningKeys.NameFromFolder(Path.Combine(Root, "b", "プロジェクト"));

        first.ShouldNotBe(second);
        first.ShouldStartWith("project-");
        first.ShouldMatch("^[a-z0-9._-]+$");
        SigningKeys.NameFromFolder(Path.Combine(Root, "a", "プロジェクト")).ShouldBe(first);
    }

    [Fact]
    public void A_folder_with_some_non_ascii_characters_keeps_its_ascii_part_and_adds_the_hash()
    {
        var name = SigningKeys.NameFromFolder(Path.Combine(Root, "café-app"));

        name.ShouldStartWith("caf-app-");
        name.ShouldMatch("^[a-z0-9._-]+$");
    }

    [Fact]
    public void A_long_name_is_capped()
    {
        var name = SigningKeys.NameFromFolder(Path.Combine(Root, new string('a', 200)));

        name.Length.ShouldBeLessThanOrEqualTo(64);
        SigningKeys.NameProblem(name).ShouldBeNull();
    }

    // NameFromFolder returns a plain string, never a violation; its regexes are linear, so a worst-case 255-char folder name finishes at once.
    [Theory(Timeout = 120_000)]
    [InlineData("!-")]
    [InlineData("--")]
    [InlineData("é-")]
    public void A_worst_case_folder_name_gets_a_valid_name_without_a_regex_timeout(string unit)
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var folder = string.Concat(Enumerable.Repeat(unit, 127));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var name = SigningKeys.NameFromFolder(Path.Combine(Root, folder));

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        SigningKeys.NameProblem(name).ShouldBeNull();
        name.Length.ShouldBeLessThanOrEqualTo(64);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("..")]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:x")]
    [InlineData("x.")]
    [InlineData("/abs")]
    [InlineData("con")]
    [InlineData("NUL")]
    [InlineData("Com1.pem")]
    [InlineData("lpt9.key.pem")]
    public void A_name_with_path_parts_is_refused(string name) => SigningKeys.NameProblem(name).ShouldNotBeNull();

    [Theory]
    [InlineData("proj")]
    [InlineData("team-alpha")]
    [InlineData("Old_Name.v2")]
    public void A_plain_name_is_accepted(string name) => SigningKeys.NameProblem(name).ShouldBeNull();
}
