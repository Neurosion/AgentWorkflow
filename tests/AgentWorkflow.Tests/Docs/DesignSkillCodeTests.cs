using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Mcp.Reading;
using AgentWorkflow.Tests.Security;
using Shouldly;

namespace AgentWorkflow.Tests.Docs;

// The design skill tells an agent which code a refused create_item carries. The code is read from a live refusal, not typed into the test.
public sealed class DesignSkillCodeTests : IDisposable
{
    private static readonly string[] Candidates = ["guard-failed", "schema-invalid"];

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-design-skill").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // TC-K5
    private async Task<string> BadFieldCode()
    {
        var store = new FileStateStore(Directory.CreateDirectory(Path.Combine(_dir, "items")).FullName);
        var built = EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(SourceTree.Root, "samples", "default.workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Message);
        var config = new Dictionary<string, string?>
        {
            ["Workflows:default:Path"] = Path.Combine(SourceTree.Root, "samples", "default.workflow.yaml"),
            ["Session:PublicKeyPath"] = TestKeys.Primary.PublicKeyPath,
            ["CallLog:Enabled"] = "false",
        };
        await using var server = await TestServer.StartAsync("human", "human-1", replace: s => built.Value!.UseFor(s), config: config);

        var result = await server.CallAsync(ToolNames.CreateItem, new() { ["type"] = "story", ["output"] = new Dictionary<string, object?> { ["no-such-field"] = 1 } });

        result.IsError.ShouldBe(true);
        return TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString()!;
    }

    // TC-K6
    [Fact]
    public async Task Every_design_skill_copy_names_the_code_a_bad_field_returns_and_not_the_other()
    {
        var code = await BadFieldCode();
        Candidates.ShouldContain(code, "create_item returned a code the skill test does not know; update Candidates and the skill together");
        var other = Candidates.Single(c => c != code);

        foreach (var root in SkillCopiesTests.Roots)
        {
            var text = File.ReadAllText(Path.Combine(SourceTree.Root, root.Path, "design", "SKILL.md"));
            text.ShouldContain($"`{code}`", customMessage: $"{root.Path}/design/SKILL.md must name `{code}`");
            text.ShouldNotContain($"`{other}`", customMessage: $"{root.Path}/design/SKILL.md names `{other}`, which create_item does not return for a bad field");
        }
    }
}
