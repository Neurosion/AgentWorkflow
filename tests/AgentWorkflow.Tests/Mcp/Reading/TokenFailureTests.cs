using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

public class TokenFailureTests
{
    private static readonly string Expired = MintWith(TestTokens.Secret, DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(-2));
    private static readonly string BadSignature = MintWith(TestTokens.Secret + "-other", DateTime.UtcNow.AddHours(1), null);

    public static TheoryData<string, string> BadTokens => new()
    {
        { Expired, "Token expired at " },
        { BadSignature, "Token not recognised (bad signature)." },
        { "a.b", "Token malformed: expected 3 dot-separated segments, got 2." },
        { "!!!.@@@.###", "Token malformed: header or payload is not valid base64url JSON." },
    };

    [Theory]
    [MemberData(nameof(BadTokens))]
    public async Task A_bad_token_is_invalid_token_with_the_reason_and_the_fix_and_never_echoes_the_token(string token, string message)
    {
        await using var server = await TestServer.StartAsync("dev");

        var result = await CallAsync(server, "get_work_item", new() { ["item"] = "AGENTWF-US-001", ["token"] = token });

        var violation = Only(result);
        result.IsError.ShouldBe(true);
        violation.Code.ShouldBe("invalid-token");
        violation.Target.ShouldBe("token");
        violation.Message.ShouldStartWith(message);
        violation.Message.ShouldContain("Obtain a fresh token");
        violation.Message.ShouldNotContain("IDX");
        Leaks(violation.Message, token).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_missing_token_is_invalid_token_saying_none_was_supplied()
    {
        await using var server = await TestServer.StartAsync("dev");

        var violation = Only(await CallAsync(server, "get_work_item", new() { ["item"] = "AGENTWF-US-001" }));

        violation.Code.ShouldBe("invalid-token");
        violation.Message.ShouldBe("No token supplied. Obtain a token and retry.");
    }

    [Fact]
    public async Task A_non_string_token_is_invalid_token_not_a_crash()
    {
        await using var server = await TestServer.StartAsync("dev");

        var violation = Only(await CallAsync(server, "get_work_item", new() { ["item"] = "AGENTWF-US-001", ["token"] = 42 }));

        violation.Code.ShouldBe("invalid-token");
        violation.Message.ShouldBe("No token supplied. Obtain a token and retry.");
    }

    [Fact]
    public async Task A_bad_token_beats_role_denial()
    {
        await using var server = await TestServer.StartAsync("dev");

        var violation = Only(await CallAsync(server, "assign", new() { ["item"] = "AGENTWF-US-001", ["token"] = Expired }));

        violation.Code.ShouldBe("invalid-token");
    }

    [Fact]
    public async Task A_bad_token_beats_a_missing_argument()
    {
        await using var server = await TestServer.StartAsync("dev");

        var violation = Only(await CallAsync(server, "get_work_item", new() { ["token"] = Expired }));

        violation.Code.ShouldBe("invalid-token");
    }

    [Fact]
    public async Task A_good_token_is_not_refused()
    {
        await using var server = await TestServer.StartAsync("dev");

        var result = await server.CallAsync("get_roles");

        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
    }

    [Fact]
    public async Task Every_tool_lists_token_as_required_exactly_once()
    {
        await using var server = await TestServer.StartAsync("dev");

        var tools = (await server.Client.ListToolsAsync(new ListToolsRequestParams(), TestContext.Current.CancellationToken)).Tools;

        tools.ShouldNotBeEmpty();
        foreach (var tool in tools)
        {
            var schema = tool.InputSchema;
            schema.GetProperty("properties").EnumerateObject().Count(p => p.Name == "token").ShouldBe(1, tool.Name);
            schema.GetProperty("required").EnumerateArray().Count(r => r.GetString() == "token").ShouldBe(1, tool.Name);
        }
    }

    // The token, any dot-separated segment, or any 8-char slice of it.
    private static IEnumerable<string> Leaks(string text, string token) =>
        new[] { token }
            .Concat(token.Split('.').Where(s => s.Length >= 8))
            .Concat(Enumerable.Range(0, Math.Max(0, token.Length - 7)).Select(i => token.Substring(i, 8)))
            .Where(text.Contains);

    private static Task<CallToolResult> CallAsync(TestServer server, string tool, Dictionary<string, object?> args) =>
        server.Client.CallToolAsync(
            new CallToolRequestParams
            {
                Name = tool,
                Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(args)),
            },
            TestContext.Current.CancellationToken).AsTask();

    private static (string Code, string Message, string? Target) Only(CallToolResult result)
    {
        var violation = TestServer.Json(result).GetProperty("violations").EnumerateArray().Single();
        return (
            violation.GetProperty("code").GetString()!,
            violation.GetProperty("message").GetString()!,
            violation.TryGetProperty("target", out var target) ? target.GetString() : null);
    }

    private static string MintWith(string secret, DateTime expires, DateTime? notBefore) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = new Dictionary<string, object> { ["workflowId"] = "default", ["role"] = "dev", ["actor"] = "a" },
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)), SecurityAlgorithms.HmacSha256),
            Expires = expires,
            NotBefore = notBefore,
        });
}
