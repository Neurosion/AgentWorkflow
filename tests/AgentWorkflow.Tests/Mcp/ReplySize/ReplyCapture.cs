using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Primitives;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Application.Tools.Enforcement.Claiming;
using AgentWorkflow.Application.Tools.Enforcement.Submitting;
using AgentWorkflow.Application.Tools.Reading;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using AgentWorkflow.Core.Tests;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.ReplySize;

// The fixture story (a copy of a real dogfood story's parts, created at backlog under the sample workflow, fixed clock) run through the
// MCP tool methods as its business analyst: get_item, claim_next, then the real `drafted` submit. Each run uses a fresh store.
internal static class ReplyCapture
{
    public static readonly IReadOnlyList<string> Tools = [ToolNames.GetItem, ToolNames.ClaimNext, ToolNames.Submit];

    private static string Workflow => Path.Combine(SourceTree.Root, "samples", "agentworkflow.workflow.yaml");

    private static string FixturePath => Path.Combine(SourceTree.Root, "tests", "AgentWorkflow.Tests", "Mcp", "ReplySize", "reply-size-fixture.json");

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class FixedActor(string id, string role) : IActorContext
    {
        public Actor Actor { get; } = new(new ActorId(id), new RoleName(role));
    }

    public static async Task<IReadOnlyList<CapturedReply>> RunAsync(CancellationToken ct) =>
        await RunAsync(ReplyIncludes.Defaults, ct);

    public static async Task<IReadOnlyList<CapturedReply>> RunAsync(ReplyIncludes include, CancellationToken ct)
    {
        var store = new InMemoryStateStore();
        var built = EngineWorld.Build(store, store, new InMemoryPlanLog(), Workflow, clock: new FixedClock(), catalog: SampleRepo.Catalog(), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        var world = built.Value!;
        var fixture = JsonNode.Parse(await File.ReadAllTextAsync(FixturePath, ct))!.AsObject();

        var architect = new FixedActor("architect-1", "architect");
        var created = await new EngineCreateItemFlow(world.Creation, world.Creates, architect).RunAsync("story", ToElement(fixture), ct);
        created.IsOk.ShouldBeTrue(created.Violation?.Code + ": " + created.Violation?.Message);
        var id = created.Value!.Id;

        var analyst = new FixedActor("analyst-1", "business-analyst");
        var read = new ReadTools(
            new EngineGetItemFlow(world.Reader, analyst, new ViewOptions()),
            new EngineQueryFlow(world.Reader, analyst, new ReportingOptions()),
            new EngineGetContextFlow(world.Reader, analyst));
        var claim = new ClaimTools(new EngineClaimFlow(world.Service, world.Claims, analyst, world.Reader, world.Reads));
        var submit = new SubmitTools(new EngineSubmitFlow(world.Service, world.Claims, analyst, world.Reader));

        var got = await read.GetItemAsync(id, include: include.GetItem, ct: ct);
        var claimed = await claim.ClaimNextAsync(id, include: include.ClaimNext, ct: ct);
        var submitted = await submit.SubmitAsync(id, ToElement(DraftedOutput(fixture)), "drafted", include: include.Submit, ct: ct);

        IReadOnlyList<CapturedReply> result = [Captured(ToolNames.GetItem, got), Captured(ToolNames.ClaimNext, claimed), Captured(ToolNames.Submit, submitted)];
        return result;
    }

    // The analyst's definition as drafted: same text, the stored criteria kept by id.
    private static JsonObject DraftedOutput(JsonObject fixture)
    {
        var criteria = fixture["criteria"]!.AsArray()
            .Select((c, i) => (JsonNode)new JsonObject { ["id"] = $"AC{i + 1}", ["text"] = c!.GetValue<string>() });
        var result = new JsonObject
        {
            ["description"] = fixture["description"]!.GetValue<string>(),
            ["use-cases"] = fixture["use-cases"]!.GetValue<string>(),
            ["criteria"] = new JsonArray([.. criteria]),
        };
        return result;
    }

    private static CapturedReply Captured(string tool, ToolReply reply)
    {
        reply.IsError.ShouldBeFalse($"{tool}: {reply.Text}");
        var result = new CapturedReply(tool, reply.Text.Length, ReplyGolden.MoveChars(reply.Text), reply.Text);
        return result;
    }

    private static JsonElement ToElement(JsonNode node) => JsonDocument.Parse(node.ToJsonString()).RootElement.Clone();
}

// The include argument passed to each captured tool; null sends the tool's defaults.
internal sealed record ReplyIncludes(string[]? GetItem, string[]? ClaimNext, string[]? Submit)
{
    public static ReplyIncludes Defaults { get; } = new(null, null, null);

    public static ReplyIncludes EveryPart { get; } = new(
        [.. ReplyShapes.GetItem.Selectable.Keys],
        [.. ReplyShapes.ClaimNext.Selectable.Keys],
        [.. ReplyShapes.Submit.Selectable.Keys]);
}
