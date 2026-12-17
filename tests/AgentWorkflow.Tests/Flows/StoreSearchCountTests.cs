using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Cli.Tool;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Mcp.Reading;
using AgentWorkflow.Tests.Security;
using Shouldly;

namespace AgentWorkflow.Tests.Flows;

// How many store searches (`Find`) each tool call runs on a fixed sample project. The counts pin the number of searches, so a change
// to how a search is served (a listing cache) must leave them equal, and a change that adds searches fails here.
public sealed class StoreSearchCountTests : IDisposable
{
    // Searches per tool call, each called once on a project of 12 open stories.
    private const int ClaimNextFinds = 2;
    private const int SubmitFinds = 0;
    private const int GetItemFinds = 1;
    private const int QueryWorkItemsFinds = 1;

    private const int Items = 12;

    private const string RootSource = "aw.test.search-count";

    private static readonly ActivitySource Roots = new(RootSource);

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-search-count").FullName;
    private readonly ConcurrentBag<Activity> _stopped = [];
    private readonly ActivityListener _listener;

    public StoreSearchCountTests()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == TelemetryNames.SourceName || s.Name == RootSource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _stopped.Add,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose()
    {
        _listener.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static string[] ServerArgs(string store) =>
    [
        $"--Workflows:default:Path={Path.Combine(TestFixtures.Dir, "server-engine.yaml")}",
        $"--Store:File:Root={store}",
        $"--Session:PublicKeyPath={TestKeys.Primary.PublicKeyPath}",
        $"--Session:PrivateKeyPath={TestKeys.Primary.EncryptedPrivateKeyPath}",
        .. TestKeys.PassphraseArgs,
        "--Identity:Role=dev",
        "--Identity:Actor=count-1",
        "--CallLog:Enabled=false",
    ];

    private static async Task Seed(string store)
    {
        var files = new FileStateStore(store);
        for (var i = 0; i < Items; i++)
        {
            var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = "story", ["title"] = $"Item {i}" };
            var seeded = await files.Seed(new ItemSnapshot($"STORY-{i + 1:000}", "open", fields, 0), TestContext.Current.CancellationToken);
            seeded.IsOk.ShouldBeTrue(seeded.Violation?.Message);
        }
    }

    // Runs one call under a root span of its own: only the store spans of that trace are this call's.
    private async Task<int> FindsOf(IToolRunner runner, string tool, JsonObject arguments)
    {
        using var root = Roots.StartActivity("call", ActivityKind.Internal).ShouldNotBeNull();
        var reply = await runner.CallAsync(tool, arguments, TestContext.Current.CancellationToken);
        reply.IsError.ShouldBeFalse(reply.Text);
        return _stopped.Count(a => a.TraceId == root.TraceId && a.OperationName == TelemetryNames.StoreSpan(TracedStore.Ops.Find));
    }

    private async Task<int[]> Counts(string store)
    {
        await Seed(store);
        await using var runner = await InProcessToolRunner.StartAsync(ServerArgs(store), TestContext.Current.CancellationToken);
        var claim = await FindsOf(runner, "claim_next", new JsonObject { ["item"] = "STORY-001" });
        var submit = await FindsOf(runner, "submit", new JsonObject { ["item"] = "STORY-001", ["trigger"] = "finish", ["output"] = new JsonObject() });
        var get = await FindsOf(runner, "get_item", new JsonObject { ["item"] = "STORY-002" });
        var query = await FindsOf(runner, "query_work_items", new JsonObject { ["fields"] = new JsonObject { ["type"] = "story", ["status"] = "review" } });
        return [claim, submit, get, query];
    }

    [Fact]
    public async Task Each_tool_call_runs_the_recorded_number_of_searches()
    {
        var counts = await Counts(Path.Combine(_dir, "a"));

        counts.ShouldBe([ClaimNextFinds, SubmitFinds, GetItemFinds, QueryWorkItemsFinds]);
    }

    [Fact]
    public async Task The_counts_are_the_same_on_a_second_identical_project()
    {
        var first = await Counts(Path.Combine(_dir, "b"));
        var second = await Counts(Path.Combine(_dir, "c"));

        second.ShouldBe(first);
    }
}
