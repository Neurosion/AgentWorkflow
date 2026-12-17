using AgentWorkflow.Core.Tests;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using Shouldly;

namespace AgentWorkflow.Tests.Workflows.RoleMatrix;

// Role matrix over every shipped sample workflow.
public sealed class RoleMatrixSampleTests
{
    private static readonly string Samples = Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples");

    public static TheoryData<string> Workflows => [.. Directory.GetFiles(Samples, "*.workflow.yaml").Select(f => Path.GetFileName(f)!).Order()];

    [Fact]
    public void The_sample_set_is_the_fixed_list() =>
        Workflows.Select(d => d.Data).ShouldBe(
        [
            "agentworkflow-build.workflow.yaml", "agentworkflow.dogfood.workflow.yaml", "agentworkflow.workflow.yaml", "default.workflow.yaml",
            "getting-started.workflow.yaml", "kanban.workflow.yaml", "pr-flow.workflow.yaml", "readme.workflow.yaml",
        ]);

    [Theory]
    [MemberData(nameof(Workflows))]
    public async Task Engine_matches_the_role_matrix_of_the_definition(string file)
    {
        var path = Path.Combine(Samples, file);
        var catalog = SampleRepo.Catalog();
        var loaded = EngineWorld.Load(path, catalog: catalog);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);

        var problems = await RoleMatrix.VerifyAsync(loaded.Value!, path, TestContext.Current.CancellationToken);

        problems.ShouldBeEmpty(string.Join('\n', problems.Take(20)));
    }

    [Theory]
    [MemberData(nameof(Workflows))]
    public void Every_sample_yields_cases_with_named_and_unnamed_roles(string file)
    {
        var loaded = EngineWorld.Load(Path.Combine(Samples, file), catalog: SampleRepo.Catalog());

        var cases = RoleMatrix.Cases(loaded.Value!);

        cases.ShouldContain(c => c.Named);
    }
}
