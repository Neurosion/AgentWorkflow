using AgentWorkflow.Core.Tests;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Stores.Obsidian;
using AgentWorkflow.Stores.Tests;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Enforcement;

// AGENTWF-US-237 measured through the MCP server on the Obsidian store (Jint): the sample workflow, a vault of filler notes, and the
// architect's claim of a defined story, its submit that files tasks, and a get_item. Each call lists the store at most once and repeats no filtered Find.
public sealed class RequestListingEvalTests : IDisposable
{
    private const int Filler = 300;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-listing").FullName;
    private readonly JintObsidianRunner _runner = new();
    private readonly EngineWorld _world;

    private static readonly string Samples = Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public RequestListingEvalTests()
    {
        var obsidian = ObsidianStore.OverCli(_runner, new ObsidianStoreOptions("items"));
        var store = ResilientStore.Wrap(obsidian, new FireRetryOptions());
        var catalog = SampleRepo.Catalog(new HostLayout(_dir));
        var built = EngineWorld.Build(
            store, store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(Samples, "agentworkflow.workflow.yaml"), catalog: catalog, workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        _world = built.Value!;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task Seed()
    {
        await Create("PROJ-1", "done", "story", null);
        for (var i = 0; i < Filler; i++) await Create($"PROJ-1.t{i:D3}", "done", "task", "PROJ-1");
        await Create("PROJ-2", "defined", "story", null, new() { ["description"] = "What and why." });
        _runner.Codes.Clear();
    }

    private async Task Create(string id, string state, string type, string? parent, Dictionary<string, object?>? extra = null)
    {
        var fields = new Dictionary<string, object?>(extra ?? []) { [HierarchyFields.Type] = type, ["title"] = id };
        if (parent is not null) fields[HierarchyFields.Parent] = parent;
        (await ((IItemCreator)_world.Store).Create(new ItemSnapshot(id, state, fields, 0), Ct)).IsOk.ShouldBeTrue(id);
    }

    // The engine without the startup audit and the telemetry snapshot: both list the store in the background and would blur the counts.
    private Task<TestServer> Start(string role) =>
        TestServer.StartAsync(role, "actor-1", s =>
        {
            _world.UseFor(s);
            foreach (var hosted in s.Where(d => d.ServiceType == typeof(IHostedService)
                && d.ImplementationType?.Name is "EngineStartup" or "WorkflowSnapshotService").ToList())
                s.Remove(hosted);
        });

    private sealed record Evals(int Total, int Listings, int Pages, int Filtered, int Reads, int Tokens);

    // A listing is a Find script's first page with no filter; a filtered Find is any Find script with one.
    private async Task<Evals> Measure(Func<Task<CallToolResult>> call)
    {
        _runner.Codes.Clear();
        var result = await call();
        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        var finds = _runner.Codes.Where(c => c.Contains("getMarkdownFiles()", StringComparison.Ordinal)).ToList();
        var evals = new Evals(
            _runner.Codes.Count,
            finds.Count(c => c.Contains("\"after\":null", StringComparison.Ordinal) && c.Contains("\"filter\":null", StringComparison.Ordinal)),
            finds.Count(c => c.Contains("\"filter\":null", StringComparison.Ordinal)),
            finds.Count(c => !c.Contains("\"filter\":null", StringComparison.Ordinal)),
            _runner.Codes.Count(c => c.Contains("return ok({text,token:H(text)})", StringComparison.Ordinal) && !c.Contains("getMarkdownFiles()", StringComparison.Ordinal)),
            _runner.Codes.Count(c => c.Contains("Promise.all", StringComparison.Ordinal)));
        return evals;
    }

    private static readonly Dictionary<string, object?> Drafted = new()
    {
        ["technical-direction"] = "Do it.",
        ["items"] = new object?[]
        {
            new Dictionary<string, object?> { ["key"] = "a", ["type"] = "task", ["title"] = "First" },
            new Dictionary<string, object?> { ["key"] = "b", ["type"] = "task", ["title"] = "Second", ["depends-on"] = new object?[] { "@a" } },
            new Dictionary<string, object?> { ["type"] = "code-review", ["title"] = "Code" },
            new Dictionary<string, object?> { ["type"] = "security-review", ["title"] = "Security" },
        },
    };

    [Fact]
    public async Task A_claim_a_story_submit_that_files_tasks_and_a_get_item_each_list_the_store_at_most_once()
    {
        await Seed();
        await using var server = await Start("architect");

        var claim = await Measure(() => server.CallAsync(ToolNames.ClaimNext));
        var submit = await Measure(() => server.CallAsync(ToolNames.Submit, new() { ["item"] = "PROJ-2", ["trigger"] = "drafted", ["output"] = Drafted }));
        var get = await Measure(() => server.CallAsync(ToolNames.GetItem, new() { ["item"] = "PROJ-2" }));

        // Before the request memo: 16, 32 and 18 evals, with 2, 9 and 10 filtered Finds; each still listed once (4 pages here).
        // Before AGENTWF-US-271 the claim's lease expiry listed the store: 9 evals, 4 of them pages.
        claim.ShouldBe(new Evals(Total: 9, Listings: 0, Pages: 0, Filtered: 4, Reads: 1, Tokens: 1), "claim_next");
        submit.Listings.ShouldBe(1, $"submit {submit}");
        submit.Filtered.ShouldBeLessThanOrEqualTo(1, $"submit {submit}");
        submit.Total.ShouldBeLessThanOrEqualTo(19, $"submit {submit}");
        get.ShouldBe(new Evals(Total: 6, Listings: 1, Pages: 4, Filtered: 1, Reads: 1, Tokens: 0), "get_item");
    }

    // AGENTWF-US-271: lease expiry asks for leased notes with one filtered Find, and the claim's candidates come from another.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_claim_named_or_not_lists_no_store(bool named)
    {
        await Seed();
        await using var server = await Start("architect");

        var claim = await Measure(() => server.CallAsync(ToolNames.ClaimNext, named ? new() { ["item"] = "PROJ-2" } : null));

        // Filtered: leased items, candidates in each claim state of the role (one queue over all its routes), the claimed story's children for the reply. The rest is the commit.
        claim.ShouldBe(new Evals(Total: 9, Listings: 0, Pages: 0, Filtered: 4, Reads: 1, Tokens: 1), "claim_next");
    }

    // Another server's claim whose lease ran out, written while this app's metadata cache still shows the note unleased.
    [Fact]
    public async Task An_expired_lease_another_server_holds_is_taken_back()
    {
        await Seed();
        _runner.Index();
        _runner.CacheLags = true;
        var other = ObsidianStore.OverCli(_runner, new ObsidianStoreOptions("items"));
        var story = (await other.Get("PROJ-2", Ct))!;
        (await other.Apply("PROJ-2", story.Token,
            [new SetField(LeaseFields.ClaimedBy, "other-server"), new SetField(LeaseFields.Expires, "2000-01-01T00:00:00.0000000+00:00")], Ct)).IsOk.ShouldBeTrue();
        await using var server = await Start("architect");

        var claim = await server.CallAsync(ToolNames.ClaimNext);

        claim.IsError.ShouldNotBe(true, TestServer.Json(claim).ToString());
        _runner.Note("items/PROJ-2.md")!.ShouldContain("claimed-by: actor-1");
    }

    // The lease the expiry read is past due, but another server renews it before the expiry commits: the renewal stands.
    [Fact]
    public async Task A_lease_another_server_renews_mid_call_is_not_expired()
    {
        await Seed();
        await using var server = await Start("architect");
        (await server.CallAsync(ToolNames.ClaimNext)).IsError.ShouldNotBe(true);
        var path = "items/PROJ-2.md";
        _runner.Edit(path, Leased(_runner.Note(path)!, "other-server", "2000-01-01T00:00:00.0000000+00:00"));
        var renewed = Leased(_runner.Note(path)!, "other-server", "2999-01-01T00:00:00.0000000+00:00");
        _runner.Codes.Clear();
        var done = false;
        _runner.Hook = (_, _) =>
        {
            if (done || _runner.Codes.Count < 2) return;
            done = true;
            _runner.Edit(path, renewed);
        };

        await server.CallAsync(ToolNames.ClaimNext);
        _runner.Hook = null;

        done.ShouldBeTrue();
        _runner.Note(path)!.ShouldContain("claimed-by: other-server");
        _runner.Note(path)!.ShouldContain("2999-01-01");
    }

    private static string Leased(string note, string holder, string expires)
    {
        var lines = note.Split('\n').Select(l =>
            l.StartsWith("claimed-by:", StringComparison.Ordinal) ? $"claimed-by: {holder}"
            : l.StartsWith("lease-expires:", StringComparison.Ordinal) ? $"lease-expires: {expires}"
            : l);
        var result = string.Join('\n', lines);
        result.ShouldContain($"claimed-by: {holder}");
        return result;
    }

    [Fact]
    public async Task A_second_request_sees_a_write_another_server_made_after_the_first()
    {
        await Seed();
        await using var server = await Start("architect");
        (await server.CallAsync(ToolNames.GetItem, new() { ["item"] = "PROJ-2" })).IsError.ShouldNotBe(true);

        var path = "items/PROJ-2.md";
        _runner.Edit(path, _runner.Note(path)!.Replace("title: PROJ-2", "title: Renamed elsewhere", StringComparison.Ordinal));
        var again = await server.CallAsync(ToolNames.GetItem, new() { ["item"] = "PROJ-2" });

        TestServer.Json(again).ToString().ShouldContain("Renamed elsewhere");
    }
}
