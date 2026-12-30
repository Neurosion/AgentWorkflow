using AgentWorkflow.Core.Commands;
using Shouldly;

namespace AgentWorkflow.Core.Tests;

// The catalog's `description:` on a command: text for readers of an export, never used to run it.
public sealed class CatalogDescriptionTests
{
    private static readonly HostLayout Host = new("");

    [Fact]
    public void Descriptions_holds_only_the_commands_that_have_one()
    {
        var parsed = CatalogCommandSource.Parse("""
            commands:
              open-worktree: {executable: git, description: "  Creates the work copy.  "}
              lint: {executable: dotnet}
            """, Host);

        parsed.Value!.Descriptions.ShouldBe(new Dictionary<string, string> { ["open-worktree"] = "  Creates the work copy.  " });
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    [InlineData("[a]")]
    public void A_blank_or_non_text_description_is_refused_like_a_blank_hint(string value)
    {
        var refused = CatalogCommandSource.Parse($"commands: {{lint: {{executable: dotnet, description: {value}}}}}", Host);

        refused.Violation!.Message.ShouldBe("commands.lint.description: expected text");
    }
}
