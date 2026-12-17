using AgentWorkflow.Application.Tools;
using AgentWorkflow.Composition;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp;

// The guard itself (TC25) and the one shared note in every tool description (TC19, TC20).
public sealed class ReplyHygieneTests
{
    private static readonly IReadOnlySet<string> Keep = new HashSet<string> { "items" };

    // TC25
    [Theory]
    [InlineData("""{"id":"x","dryRun":false,"n":0}""")]
    [InlineData("""{"items":[],"truncated":false}""")]
    [InlineData("""{"items":[{"type":"t","schema":{"const":null,"required":[],"items":{}}}]}""")]
    public void TC25_clean_replies_pass(string reply) => ReplyHygiene.ShouldHaveNoEmptyKeys(reply, Keep);

    [Theory]
    [InlineData("""{"a":{"b":null}}""", "$.a.b")]
    [InlineData("""{"a":{"b":[]}}""", "$.a.b")]
    [InlineData("""{"a":[{"b":{}}]}""", "$.a[0].b")]
    [InlineData("""{"a":{"items":[]}}""", "$.a.items")]
    [InlineData("""{"other":[]}""", "$.other")]
    public void TC25_an_empty_key_fails_and_the_message_names_its_path(string reply, string path)
    {
        var failure = Should.Throw<Exception>(() => ReplyHygiene.ShouldHaveNoEmptyKeys(reply, Keep));

        failure.Message.ShouldContain(path);
    }

    private static IEnumerable<ToolDefinition> Definitions() =>
        new[] { ToolProfile.Agent, ToolProfile.Operator }.SelectMany(p => new ToolCatalog(p).Definitions);

    // TC19
    [Fact]
    public void TC19_every_tool_description_ends_with_the_omission_note_once()
    {
        foreach (var tool in Definitions())
        {
            tool.Description.EndsWith(ToolReply.OmissionNote, StringComparison.Ordinal).ShouldBeTrue(tool.Name);
            (tool.Description.Split(ToolReply.OmissionNote).Length - 1).ShouldBe(1, tool.Name);
        }

        System.Text.RegularExpressions.Regex.IsMatch(ToolReply.OmissionNote, @"\b[a-z]+_[a-z_]+\b").ShouldBeFalse();
        ToolReply.OmissionNote.ShouldContain("null");
        ToolReply.OmissionNote.ShouldContain("absent");
    }

    // TC20
    [Fact]
    public void TC20_no_per_field_empty_notes_remain()
    {
        string[] banned = [@"empty when none", @"empty list when", @"null when", @"empty list = none", @"empty findings = clean", @"empty = none"];
        foreach (var tool in Definitions())
        {
            var text = (tool.Description.Replace(ToolReply.OmissionNote, "") + " " + tool.InputSchema.GetRawText());
            foreach (var pattern in banned)
            {
                System.Text.RegularExpressions.Regex.IsMatch(text, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    .ShouldBeFalse($"{tool.Name}: {pattern}");
            }
        }
    }
}
