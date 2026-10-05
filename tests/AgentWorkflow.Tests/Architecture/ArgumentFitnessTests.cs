using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Application;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Argument validation has one owner and covers every registered tool, so a new tool cannot skip it.
public partial class ArgumentFitnessTests
{
    private const string Owner = "src/AgentWorkflow.Mcp/ToolArguments.cs";

    [GeneratedRegex(@"\bInvalidArgument\b")]
    private static partial Regex InvalidArgumentCode();

    // Tool name → a role the sample workflow lets call it.
    public static TheoryData<string, string> ToolRoles
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var tool in Registered())
            {
                data.Add(tool, RoleFor(tool));
            }

            return data;
        }
    }

    private static IEnumerable<string> Registered()
    {
        using var host = TestServer.Build([]);
        return [.. host.Services.GetServices<McpServerTool>().Select(t => t.ProtocolTool.Name)];
    }

    private static string RoleFor(string tool) =>
        RoleTools.Roles(WorkflowYaml.Definition).First(r => RoleTools.For(WorkflowYaml.Definition, r).Contains(tool)).Value;

    private static IEnumerable<string> Required(JsonElement schema) =>
        schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).Where(n => n != "token");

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
            _ => "AW-US-1",
        };
    }

    private static async Task<(TestServer Server, JsonElement Schema)> StartAsync(string tool, string role)
    {
        var vault = new FakeVault().Add("AW-US-1", Notes.Typed("story", "in-progress"));
        var server = await TestServer.StartAsync(role, replace: s => s.AddSingleton(new HttpClient(vault.Handler)));
        var schema = (await server.Client.ListToolsAsync(new ListToolsRequestParams(), TestContext.Current.CancellationToken)).Tools
            .Single(t => t.Name == tool).InputSchema;
        return (server, schema);
    }

    [Fact]
    public void The_invalid_argument_code_is_used_only_in_ToolArguments()
    {
        var files = new[] { "AgentWorkflow.Domain", "AgentWorkflow.Application", "AgentWorkflow.Infrastructure", "AgentWorkflow.Mcp" }
            .SelectMany(SourceTree.CSharpFiles)
            .Where(f => InvalidArgumentCode().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/'));

        files.ShouldBe([Owner]);
    }

    [Theory]
    [MemberData(nameof(ToolRoles))]
    public async Task A_call_with_only_the_token_names_the_first_required_parameter_or_is_not_an_argument_failure(string tool, string role)
    {
        var (server, schema) = await StartAsync(tool, role);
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
    public async Task A_call_built_from_the_schema_is_never_an_argument_failure(string tool, string role)
    {
        var (server, schema) = await StartAsync(tool, role);
        await using var _ = server;
        var args = Required(schema).ToDictionary(n => n, n => Sample(schema.GetProperty("properties").GetProperty(n)));

        var result = await server.CallAsync(tool, args);

        (TestServer.Json(result).TryGetProperty("violations", out var v)
            ? v.EnumerateArray().Select(x => x.GetProperty("code").GetString())
            : []).ShouldNotContain("invalid-argument");
    }
}
