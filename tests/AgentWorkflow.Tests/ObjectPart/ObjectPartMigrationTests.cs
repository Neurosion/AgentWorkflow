using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Application;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Tests.Mcp.Reading;
using Shouldly;
using static AgentWorkflow.Tests.ObjectPart.ObjectPartSubmitTests;

namespace AgentWorkflow.Tests.ObjectPart;

// Items written before the part was structured (free-text design) and what a command can read of the part. Observed, asserted exactly.
public class ObjectPartMigrationTests
{
    private const string Legacy = "Free-text design from before the part was an object.";

    private static async Task<TestServer> LegacyAsync(string state)
    {
        var server = await StartAsync(state: null);
        await server.SeedAsync(ItemId, state, "story", fields: new Dictionary<string, object?>
        {
            ["title"] = "Legacy",
            ["design"] = Legacy,
            [LeaseFields.ClaimedBy] = Actor,
            [LeaseFields.Expires] = "2099-01-01T00:00:00Z",
        });
        return server;
    }

    private static (string Code, string Message) Refusal(JsonElement error)
    {
        var violation = error.GetProperty("violations")[0];
        var result = (violation.GetProperty("code").GetString()!, violation.GetProperty("message").GetString()!);
        return result;
    }

    [Fact]
    public async Task Legacy_string_design_reads_back_as_the_string()
    {
        await using var server = await LegacyAsync("drafted");

        var item = TestServer.Json(await server.CallAsync(ToolNames.GetItem, new() { ["item"] = ItemId }));

        item.GetProperty("parts").GetProperty("design").ValueKind.ShouldBe(JsonValueKind.String);
        item.GetProperty("parts").GetProperty("design").GetString().ShouldBe(Legacy);
    }

    [Fact]
    public async Task Amending_a_legacy_item_with_an_object_replaces_the_string()
    {
        await using var server = await LegacyAsync("drafted");
        var amended = Design();

        var result = await SubmitAsync(server, "design-amend", amended);

        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        JsonNode.Parse((await StoredDesignAsync(server)).GetRawText())!.ToJsonString().ShouldBe(amended.ToJsonString());
    }

    [Fact]
    public async Task Resubmitting_drafting_on_a_legacy_item_replaces_the_string()
    {
        await using var server = await LegacyAsync("drafting");
        var design = Design();

        var result = await SubmitAsync(server, "drafted", design);

        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        JsonNode.Parse((await StoredDesignAsync(server)).GetRawText())!.ToJsonString().ShouldBe(design.ToJsonString());
    }

    [Fact]
    public async Task Whitespace_only_text_passes_min_length_one()
    {
        await using var server = await StartAsync();
        var design = Design(" ", " ");

        var result = await SubmitAsync(server, "drafted", design);

        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        (await StoredDesignAsync(server)).GetProperty("approach").GetString().ShouldBe(" ");
    }

    private static async Task<TestServer> BeforeServerAsync()
    {
        var config = TestServer.Config(Path.Combine(TestFixtures.Dir, "object-part", "workflow-before.yaml"));
        config["Commands:Path"] = Path.Combine(TestFixtures.Dir, "object-part", "commands.yaml");
        var server = await TestServer.StartAsync(config, replace: null, token: TestTokens.Mint("default", "dev", Actor));
        await server.SeedAsync(ItemId, "drafted", "story", fields: new Dictionary<string, object?> { ["title"] = "Before" });
        return server;
    }

    // AC17: a before step cannot be given the part. A placeholder takes scalars only (CommandCatalog.Variables skips maps and
    // lists), so `{output.design}` stays literal and fails the input pattern. The reuses paths are unreachable to a command.
    [Fact]
    public async Task Before_command_cannot_receive_the_object_part()
    {
        await using var server = await BeforeServerAsync();

        var refused = await SubmitAsync(server, "design-amend", Design());

        refused.IsError.ShouldBe(true);
        Refusal(TestServer.Json(refused)).ShouldBe(("invalid-input", "Input 'path' does not match its pattern."));
    }

    // Control for the test above: the same command takes a scalar placeholder, so the refusal is about the object, not the setup.
    [Fact]
    public async Task Before_command_receives_a_scalar_placeholder()
    {
        await using var server = await BeforeServerAsync();

        var result = await SubmitAsync(server, "design-check", Design());

        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
    }
}
