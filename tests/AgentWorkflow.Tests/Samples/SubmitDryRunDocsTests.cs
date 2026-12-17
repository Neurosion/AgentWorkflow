using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// The submit tool's argument is `dryRun`; the docs must not teach the old snake_case name.
public class SubmitDryRunDocsTests
{
    private static string Doc(params string[] path) => File.ReadAllText(Path.Combine([SourceTree.Root, .. path]));

    [Theory]
    [InlineData("docs/workflow-reference.md")]
    [InlineData("samples/claude-code/plugin/docs/workflow-reference.md")]
    public void The_workflow_reference_names_the_submit_option_dryRun(string path) =>
        Doc(path.Split('/')).ShouldContain("dryRun: true");

    [Theory]
    [InlineData("docs/workflow-reference.md")]
    [InlineData("samples/claude-code/plugin/docs/workflow-reference.md")]
    [InlineData("docs/user-guide.md")]
    public void No_doc_uses_the_snake_case_dry_run_name(string path) =>
        Doc(path.Split('/')).ShouldNotContain("dry_run", Case.Sensitive);
}
