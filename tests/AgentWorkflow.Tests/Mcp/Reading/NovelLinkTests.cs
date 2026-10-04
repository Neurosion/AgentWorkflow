using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

// A link type found in no code or sample works end to end from the workflow YAML alone.
public sealed class NovelLinkTests : IDisposable
{
    private const string Yaml = """
        id: Novel
        flag-type: flag
        roles: [dev, human]
        actions:
          claim: {roles: dev, lease: true}
        types:
          job:
            id-suffix: J
            initial: open
            states:
              open:
                actions:
                  claim: {to: working}
              working:
                actions:
                  finish: {roles: dev, to: done, output: {relations: [cites]}}
                  reclaim: {roles: system, to: open, when: {lease: expired}}
              done: {kind: terminal, satisfies-dependencies: true}
          flag:
            id-suffix: F
            initial: open
            states:
              open:
                actions:
                  resolve: {roles: human, to: closed}
              closed: {kind: terminal}
        children:
          - {parent: "*", child: flag}
        links:
          - {name: cites, sources: [job], targets: [job], cardinality: many, cycles: true, inverse: cited-by}
        """;

    private readonly FakeVault _vault = new();
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"novel-{Guid.NewGuid():N}.workflow.yaml");

    public NovelLinkTests() => File.WriteAllText(_path, Yaml);

    public void Dispose() => File.Delete(_path);

    private static async Task<JsonElement> Ok(Task<ModelContextProtocol.Protocol.CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        return TestServer.Json(result);
    }

    // TC37
    [Fact]
    public async Task A_link_type_declared_only_in_yaml_is_accepted_stored_on_its_source_and_shown_inverted_on_the_target()
    {
        _vault.Add("J1", Notes.Typed("job", "open")).Add("J2", Notes.Typed("job", "open"));
        var config = TestServer.Config();
        config["Workflows:default:Path"] = _path;
        await using var server = await TestServer.StartAsync("dev", "dev-1", s => s.AddSingleton(new HttpClient(_vault.Handler)), config);

        var claimed = (await Ok(server.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" }))).GetProperty("item").GetString()!;
        await Ok(server.CallAsync(ToolNames.Submit, new()
        {
            ["item"] = claimed,
            ["trigger"] = "finish",
            ["output"] = new Dictionary<string, object?> { ["relations"] = new Dictionary<string, object?> { ["cites"] = new[] { "J2" } } },
        }));

        claimed.ShouldBe("J1");
        _vault.Markdown("J1").ShouldNotBeNull().ShouldContain("cites:");
        _vault.Markdown("J2").ShouldNotBeNull().ShouldNotContain("cites");
        var view = await Ok(server.CallAsync(ToolNames.GetWorkItem, new() { ["item"] = "J2" }));
        view.GetProperty("relations").EnumerateArray().Select(r => (r.GetProperty("kind").GetString(), r.GetProperty("target").GetString()))
            .ShouldBe([("cited-by", "J1")]);
    }
}
