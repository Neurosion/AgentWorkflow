using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Mcp;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Shouldly;
using AgentWorkflow.Application;

namespace AgentWorkflow.Tests.Architecture;

// Argument validation has one owner and covers every registered tool, so a new tool cannot skip it.
public partial class ArgumentFitnessTests
{
    private const string Owner = "src/AgentWorkflow.Application/Tools/ToolArguments.cs";

    [GeneratedRegex(@"\bInvalidArgument\b")]
    private static partial Regex InvalidArgumentCode();

    private static readonly string Fixture = Path.Combine(TestFixtures.Dir, "server-engine.yaml");

    // Tool name → a role the server fixture lets call it, under each identity mode (connected: no token argument).
    public static TheoryData<string, string, bool> ToolRoles
    {
        get
        {
            var data = new TheoryData<string, string, bool>();
            foreach (var tool in Registered())
            {
                data.Add(tool, RoleFor(tool), false);
                data.Add(tool, RoleFor(tool), true);
            }

            return data;
        }
    }

    private static IEnumerable<string> Registered()
    {
        using var host = TestServer.Build([]);
        return [.. host.Services.GetServices<McpServerTool>().Select(t => t.ProtocolTool.Name)];
    }

    // The role comes from the definition's own grants, never from this test.
    private static string RoleFor(string tool)
    {
        var def = EngineWorld.Load(Fixture).Value!;
        var access = new EngineAccess(def.Actions, def.Reads!, CreateOffer.Of(def.Actions, def.Initials));
        return access.Roles.Where(r => access.For(r).Contains(tool)).Order(StringComparer.Ordinal).First();
    }

    private static IEnumerable<string> Required(JsonElement schema) =>
        schema.TryGetProperty("required", out var required) ? required.EnumerateArray().Select(e => e.GetString()!).Where(n => n != "token") : [];

    private static object? Sample(JsonElement property)
    {
        if (!property.TryGetProperty("type", out var type))
        {
            return new Dictionary<string, object>();
        }

        var name = type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(t => t.GetString()).First(t => t != "null") : type.GetString();
        return name switch
        {
            "boolean" => false,
            "number" or "integer" => 1,
            "array" => Array.Empty<object>(),
            "object" => new Dictionary<string, object>(),
            _ => "STORY-001",
        };
    }

    private static async Task<(TestServer Server, JsonElement Schema)> StartAsync(string tool, string role, bool connected)
    {
        var server = connected ? await TestServer.StartConnectedAsync(role) : await TestServer.StartAsync(role);
        await server.SeedAsync("STORY-001", "working", "story");
        var schema = (await server.Client.ListToolsAsync(new ListToolsRequestParams(), TestContext.Current.CancellationToken)).Tools
            .Single(t => t.Name == tool).InputSchema;
        return (server, schema);
    }

    [Fact]
    public void The_create_tool_is_registered_and_covered()
    {
        Registered().ShouldContain(ToolNames.CreateItem);
        ToolRoles.Count(r => r.Data.Item1 == ToolNames.CreateItem).ShouldBeGreaterThan(0);
    }

    [Fact]
    public void The_invalid_argument_code_is_used_only_in_ToolArguments()
    {
        var files = new[] { "AgentWorkflow.Application", "AgentWorkflow.Composition", "AgentWorkflow.Mcp", "AgentWorkflow.Cli" }
            .SelectMany(SourceTree.CSharpFiles)
            .Where(f => InvalidArgumentCode().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/'));

        files.ShouldBe([Owner]);
    }

    [Theory]
    [MemberData(nameof(ToolRoles))]
    public async Task A_call_with_only_the_token_names_the_first_required_parameter_or_is_not_an_argument_failure(string tool, string role, bool connected)
    {
        var (server, schema) = await StartAsync(tool, role, connected);
        await using var _ = server;
        var required = Required(schema).ToList();

        var result = await server.CallAsync(tool);

        var codes = TestServer.Json(result).TryGetProperty("violations", out var v)
            ? v.EnumerateArray().Select(x => (x.GetProperty("code").GetString(), x.TryGetProperty("target", out var t) ? t.GetString() : null)).ToList()
            : [];
        if (required.Count > 0)
        {
            codes.ShouldBe([("invalid-argument", required[0])]);
        }
        else
        {
            codes.ShouldNotContain(c => c.Item1 == "invalid-argument");
        }
    }

    [Theory]
    [MemberData(nameof(ToolRoles))]
    public async Task A_call_built_from_the_schema_is_never_an_argument_failure(string tool, string role, bool connected)
    {
        var (server, schema) = await StartAsync(tool, role, connected);
        await using var _ = server;
        var args = Required(schema).ToDictionary(n => n, n => Sample(schema.GetProperty("properties").GetProperty(n)));

        var result = await server.CallAsync(tool, args);

        (TestServer.Json(result).TryGetProperty("violations", out var v)
            ? v.EnumerateArray().Select(x => x.GetProperty("code").GetString())
            : []).ShouldNotContain("invalid-argument");
    }
}
