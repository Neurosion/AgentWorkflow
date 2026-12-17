using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.Obsidian;
using AgentWorkflow.Tests.Mcp.Reading;
using Shouldly;
using static AgentWorkflow.Tests.ObjectPart.ObjectPartSubmitTests;

namespace AgentWorkflow.Tests.ObjectPart;

// How the capped object part displays as markdown and what dev and reviewer stages read. Observed behavior, asserted exactly.
public class ObjectPartReadTests
{
    private static PartDefinition DesignPart()
    {
        var loaded = EngineWorld.Load(WorkflowPath);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Message);
        var result = loaded.Value!.Parts!.Parts["design"];
        return result;
    }

    private static async Task<JsonElement> ContextAsync(TestServer server, string stage, string? part = null, bool parent = false)
    {
        var args = new Dictionary<string, object?> { ["item"] = ItemId, ["stage"] = stage };
        if (part is not null) args["part"] = part;
        if (parent) args["parent"] = true;
        var read = await server.CallAsync(ToolNames.GetContext, args);
        var result = TestServer.Json(read);
        return result;
    }

    private static (string Code, string Message, string Target) Refusal(JsonElement error)
    {
        var violation = error.GetProperty("violations")[0];
        var result = (violation.GetProperty("code").GetString()!, violation.GetProperty("message").GetString()!, violation.GetProperty("target").GetString()!);
        return result;
    }

    private static async Task<TestServer> StoredServerAsync(JsonObject design)
    {
        var server = await StartAsync();
        (await SubmitAsync(server, "drafted", design)).IsError.ShouldNotBe(true);
        return server;
    }

    // Display form of the stored object: PartDisplay gives no markdown form; Obsidian keeps it as frontmatter YAML and warns.
    // The Jint markdown render is Stores.Tests-only and is not exercised here.
    private static void AssertInlineDisplay(JsonElement stored)
    {
        var part = DesignPart();
        var display = PartDisplay.Of(part);
        var planned = ObsidianLayout.Plan(new PartLayout([part]));

        display.IsOk.ShouldBeTrue();
        display.Value!.Form.ShouldBe(PartForm.Inline);
        display.Value.Text(stored).ShouldBe(stored.GetRawText());
        planned.IsOk.ShouldBeTrue();
        planned.Value.Layout.Body.ShouldBeEmpty();
        planned.Value.Warnings.Select(w => (w.Code, w.Message, w.Target))
            .ShouldBe([("part-unhinted", "stored as frontmatter YAML", "design")]);
        foreach (var value in new[] { "Use one object part", "Submit, then read", "IFoo.Bar", "display unknown", "src/A.cs", "A.B", "call it", "flat parts" })
            display.Value.Text(stored)!.ShouldContain(value);
    }

    [Fact]
    public async Task Object_part_displays_inline_with_an_unhinted_warning_and_no_markdown_sections()
    {
        await using var server = await StoredServerAsync(Design());

        AssertInlineDisplay(await StoredDesignAsync(server));
    }

    [Fact]
    public async Task Amended_part_displays_the_same_way()
    {
        await using var server = await StoredServerAsync(Design());
        (await SubmitAsync(server, "design-amend", Design("Amended approach", "Amended flow"))).IsError.ShouldNotBe(true);

        var stored = await StoredDesignAsync(server);

        stored.GetProperty("approach").GetString().ShouldBe("Amended approach");
        var display = PartDisplay.Of(DesignPart());
        display.Value!.Form.ShouldBe(PartForm.Inline);
        display.Value.Text(stored).ShouldBe(stored.GetRawText());
    }

    [Theory]
    [InlineData("dev")]
    [InlineData("reviewer")]
    public async Task Stage_context_returns_every_subfield_of_the_part(string role)
    {
        var config = TestServer.Config(WorkflowPath);
        await using var writer = await TestServer.StartAsync(config, replace: null, token: TestTokens.Mint("default", "dev", Actor));
        await writer.SeedAsync(ItemId, "drafting", "story", fields: new Dictionary<string, object?>
        {
            ["title"] = "Object part",
            [LeaseFields.ClaimedBy] = Actor,
            [LeaseFields.Expires] = "2099-01-01T00:00:00Z",
        });
        (await SubmitAsync(writer, "drafted", Design())).IsError.ShouldNotBe(true);
        await using var server = await TestServer.StartAsync(config, replace: null, token: TestTokens.Mint("default", role, "reader-1"));

        var context = await ContextAsync(server, "reviewing");

        var text = context.GetProperty("parts").GetProperty("design").GetString()!;
        JsonNode.Parse(text)!.ToJsonString().ShouldBe(Design().ToJsonString());
    }

    // The parent=true read uses root STORY-001, which has no parent and whose stage declares no parent parts. It shows the refusal
    // text for a missing parent part, not that a dotted sub-field name is refused on a real parent read.
    [Fact]
    public async Task Single_subfield_request_is_refused_whole_part_only()
    {
        await using var server = await StoredServerAsync(Design());

        var own = await ContextAsync(server, "reviewing", "design.approach");
        var parent = await ContextAsync(server, "reviewing", "design.approach", parent: true);
        var wholeOwn = await ContextAsync(server, "reviewing", "design");

        const string needsParent = "Fetching a part needs parent=true; only parent parts are fetchable.";
        Refusal(own).ShouldBe(("part-not-readable", needsParent, "design.approach"));
        Refusal(parent).ShouldBe(("part-not-readable", "Part 'design.approach' is not a parent part this stage declares and the parent holds.", "design.approach"));
        Refusal(wholeOwn).ShouldBe(("part-not-readable", needsParent, "design"));
    }

    [Fact]
    public async Task Stage_not_declaring_the_part_does_not_return_it()
    {
        await using var server = await StoredServerAsync(Design());

        var context = await ContextAsync(server, "backlog");

        context.GetProperty("parts").TryGetProperty("design", out _).ShouldBeFalse();
    }
}
