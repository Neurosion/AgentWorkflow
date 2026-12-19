using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Docs;

// A value fitting none of its shapes is one refusal line: the docs say so and the plugin copies match their sources (TC25).
public class OutputBranchRefusalDocsTests
{
    private static string Read(string path) => File.ReadAllText(Path.Combine(SourceTree.Root, path));

    [Theory]
    [InlineData("docs/agents/workflow-loop.md")]
    [InlineData("docs/tool-reference.md")]
    [InlineData("samples/claude-code/plugin/docs/agents/workflow-loop.md")]
    [InlineData("samples/claude-code/plugin/docs/tool-reference.md")]
    public void TC25_docs_state_a_value_fitting_no_shape_is_one_problem(string doc)
    {
        var text = Read(doc);

        text.ShouldContain("fits none of its accepted shapes");
        text.ShouldContain("is one problem listing them");
    }

    [Theory]
    [InlineData("docs/agents/workflow-loop.md", "samples/claude-code/plugin/docs/agents/workflow-loop.md")]
    [InlineData("docs/tool-reference.md", "samples/claude-code/plugin/docs/tool-reference.md")]
    public void TC25_plugin_copies_match_their_sources(string source, string copy)
    {
        Read(copy).ShouldBe(Read(source));
    }
}
