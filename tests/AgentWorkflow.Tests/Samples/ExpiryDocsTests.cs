using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// TC-50: the docs say expiry runs effects and rollups, and the shipped plugin copies carry the same words.
public class ExpiryDocsTests
{
    private const string Sentence = "its declared effects fire and the parents' advance rules apply";

    private static string Doc(params string[] path) => File.ReadAllText(Path.Combine([SourceTree.Root, .. path]));

    [Theory]
    [InlineData("docs")]
    [InlineData("samples/claude-code/plugin/docs")]
    public void The_workflow_reference_says_expiry_fires_effects_and_rollups(string dir)
    {
        var text = Doc(dir.Split('/').Append("workflow-reference.md").ToArray());

        text.ShouldContain(Sentence);
        text.ShouldNotContain("expiry runs no effects", Case.Insensitive);
    }

    [Fact]
    public void The_plugin_workflow_reference_equals_the_source() =>
        Doc("samples", "claude-code", "plugin", "docs", "workflow-reference.md").ReplaceLineEndings()
            .ShouldBe(Doc("docs", "workflow-reference.md").ReplaceLineEndings());

    [Theory]
    [InlineData("docs")]
    [InlineData("samples/claude-code/plugin/docs")]
    public void The_user_guide_says_a_swept_item_gets_its_effects_and_rollups(string dir) =>
        Doc(dir.Split('/').Append("user-guide.md").ToArray()).ShouldContain("its effects and parent rollups run as for a normal move");
}
