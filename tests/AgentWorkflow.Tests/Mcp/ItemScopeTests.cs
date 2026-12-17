using System.IO.Pipelines;
using System.Text.Json;
using AgentWorkflow.Mcp;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Tests.Security;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using AgentWorkflow.Application;

namespace AgentWorkflow.Tests.Mcp;

// A credential minted for one item cannot act on any other, whatever tool or argument it uses.
public sealed class ItemScopeTests
{
    private const string Own = "STORY-001";
    private const string Other = "STORY-002";


    private sealed class Connected(IHost host, McpClient client) : IAsyncDisposable
    {
        // Every seeded item's state and token: a refused call leaves it as it was.
        public async Task<string> StoreAsync()
        {
            var store = host.Services.GetRequiredService<EngineWorld>().Store;
            var seen = new List<string>();
            foreach (var id in new[] { Own, Other })
            {
                var item = (await store.Get(id, TestContext.Current.CancellationToken))!;
                seen.Add($"{item.Id}:{item.State}:{item.Token}");
            }

            return string.Join(",", seen);
        }

        public async Task<CallToolResult> CallAsync(string tool, Dictionary<string, object?>? args = null) =>
            await client.CallToolAsync(
                new CallToolRequestParams
                {
                    Name = tool,
                    Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(args ?? []))!,
                },
                TestContext.Current.CancellationToken);

        public async ValueTask DisposeAsync()
        {
            await client.DisposeAsync();
            await host.StopAsync(CancellationToken.None);
            host.Dispose();
        }
    }

    // A connection-mode server whose credential is minted for the role and (when given) one item.
    private async Task<Connected> Start(string role, string? item, string? profile = null)
    {
        var credential = SignedTokenMinter.Ecdsa(
            Options.Create(new TokenOptions { PrivateKeyPath = TestKeys.Primary.PrivateKeyPath, Lifetime = TimeSpan.FromHours(1) }),
            TimeProvider.System).Mint(new TokenClaims("default", role, $"{role}-1", item));
        Pipe toServer = new(), fromServer = new();
        var host = TestServer.Build([], TestServer.ConnectedConfig(credential, profile: profile), null, toServer, fromServer);
        await host.StartAsync(TestContext.Current.CancellationToken);
        await TestServer.SeedAsync(host.Services, Own, "open", "story");
        await TestServer.SeedAsync(host.Services, Other, "open", "story");
        var client = await McpClient.CreateAsync(
            new StreamClientTransport(toServer.Writer.AsStream(), fromServer.Reader.AsStream()), cancellationToken: TestContext.Current.CancellationToken);
        return new Connected(host, client);
    }

    private static string Code(CallToolResult result)
    {
        result.IsError.ShouldBe(true);
        return TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString()!;
    }

    // Tool, a role that may call it, and the argument that names the item.
    public static TheoryData<string, string, string> ItemTools => new()
    {
        { ToolNames.ClaimNext, "dev", "item" },
        { ToolNames.Submit, "dev", "item" },
        { ToolNames.Assign, "human", "item" },
        { ToolNames.CheckFileScope, "dev", "item" },
        { ToolNames.GetItem, "dev", "item" },
        { ToolNames.GetContext, "dev", "item" },


    };

    private static Dictionary<string, object?> Args(string argument, object? item) => new()
    {
        [argument] = item,
        ["role"] = "dev",
        ["stage"] = "open",
        ["path"] = "src/a.cs",
        ["output"] = new { },
    };

    [Theory]
    [MemberData(nameof(ItemTools))]
    public async Task A_credential_for_one_item_is_refused_on_another_and_nothing_is_written(string tool, string role, string argument)
    {
        await using var server = await Start(role, Own);

        var before = await server.StoreAsync();

        var code = Code(await server.CallAsync(tool, Args(argument, Other)));

        code.ShouldBe("item-out-of-scope");
        (await server.StoreAsync()).ShouldBe(before);
    }

    // Keeps the theory above in step with the table.
    [Fact]
    public void The_theory_covers_every_item_naming_tool() =>
        ItemTools.Select(d => d.Data.Item1).Order().ShouldBe(
            ItemScope.Rules.Where(r => r.Value is ItemScopeRule.Names).Select(r => r.Key).Order());

    [Fact]
    public async Task A_scoped_claim_without_an_item_is_refused()
    {
        await using var server = await Start("dev", Own);

        var before = await server.StoreAsync();

        Code(await server.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" })).ShouldBe("item-out-of-scope");
        (await server.StoreAsync()).ShouldBe(before);
    }

    // ready and sentBack listings go through query_work_items now, so the one refusal covers them.
    [Theory]
    [InlineData(null)]
    [InlineData("ready")]
    [InlineData("sentBack")]
    public async Task Querying_work_items_is_refused_to_a_scoped_credential(string? listing)
    {
        await using var server = await Start("dev", Own);

        Code(await server.CallAsync(ToolNames.QueryWorkItems, listing is null ? [] : new() { [listing] = true })).ShouldBe("item-out-of-scope");
    }

    [Theory]
    [InlineData(ToolNames.WorkflowSummary)]
    [InlineData(ToolNames.CheckRelations)]
    public async Task Operator_tools_that_range_over_every_item_are_refused_to_a_scoped_credential(string tool)
    {
        await using var server = await Start("human", Own, "operator");

        Code(await server.CallAsync(tool)).ShouldBe("item-out-of-scope");
    }

    [Fact]
    public async Task A_non_string_item_cannot_pass_for_the_credentials_item()
    {
        await using var server = await Start("dev", Own);

        Code(await server.CallAsync(ToolNames.GetItem, Args("item", new[] { Own }))).ShouldBe("item-out-of-scope");
    }

    [Theory]
    [InlineData("story-001")]
    [InlineData(" STORY-001")]
    public async Task The_item_must_match_the_credentials_item_exactly(string spelling)
    {
        await using var server = await Start("dev", Own);

        Code(await server.CallAsync(ToolNames.GetItem, Args("item", spelling))).ShouldBe("item-out-of-scope");
    }

    [Fact]
    public async Task The_credentials_own_item_is_served()
    {
        await using var server = await Start("dev", Own);

        var claim = await server.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev", ["item"] = Own });

        claim.IsError.ShouldNotBe(true);
        TestServer.Json(claim).GetProperty("item").GetString().ShouldBe(Own);
        (await server.CallAsync(ToolNames.GetItem, new() { ["item"] = Own })).IsError.ShouldNotBe(true);
    }

    [Fact]
    public async Task Tools_that_touch_no_item_stay_available_to_a_scoped_credential()
    {
        await using var agent = await Start("human", Own);
        await using var @operator = await Start("human", Own, "operator");

        (await agent.CallAsync(ToolNames.GetWorkflow)).IsError.ShouldNotBe(true);
        (await @operator.CallAsync(ToolNames.GetRoleTools)).IsError.ShouldNotBe(true);
        // create_item names no existing item: the scope check lets it through to the tool's own checks.
        Code(await agent.CallAsync(ToolNames.CreateItem, new() { ["type"] = "none", ["output"] = new { } })).ShouldNotBe("item-out-of-scope");
    }

    [Fact]
    public async Task A_credential_without_an_item_is_not_restricted()
    {
        await using var server = await Start("dev", null);

        (await server.CallAsync(ToolNames.GetItem, new() { ["item"] = Other })).IsError.ShouldNotBe(true);
        (await server.CallAsync(ToolNames.QueryWorkItems, new() { ["ready"] = true })).IsError.ShouldNotBe(true);
    }

    [Fact]
    public async Task The_role_gate_answers_before_the_item_check()
    {
        await using var server = await Start("dev", Own);

        Code(await server.CallAsync(ToolNames.Assign, new() { ["item"] = Other })).ShouldBe("role-denied");
    }
}
