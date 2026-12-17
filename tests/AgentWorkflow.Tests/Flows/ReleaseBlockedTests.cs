using System.Text.Json;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Primitives;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Stores.FileSystem;
using Shouldly;

namespace AgentWorkflow.Tests.Flows;

// submit on an item whose reconcile blocks it: every move is refused except `release`, which takes only `{}` and only from the holder.
public sealed class ReleaseBlockedTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-release-blocked").FullName;
    private readonly FileStateStore _store;
    private readonly EngineWorld _world;

    private const string Yaml = """
        roles: [dev]
        label: title
        actions:
          claim: {lease: true}
        parts:
          title: {type: string}
        types:
          task:
            initial: backlog
            states:
              backlog:
                actions:
                  claim: {roles: dev, to: working}
              working:
                actions:
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
                  release: {roles: dev, to: backlog, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {}
        """;

    private sealed class FixedActor(string id) : IActorContext
    {
        public Actor Actor => new(new ActorId(id), new RoleName("dev"));
    }

    public ReleaseBlockedTests()
    {
        File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), Yaml);
        _store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(_dir, "workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        _world = built.Value!;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private Task<Outcome<SubmitView>> Run(string actor, string json, string? trigger, bool dryRun = false) =>
        new EngineSubmitFlow(_world.Service, _world.Claims, new FixedActor(actor), _world.Reader)
            .RunAsync("A", JsonDocument.Parse(json).RootElement, trigger, dryRun, Ct);

    private async Task Seed(string? parent, string holder = "dev-1")
    {
        var fields = new Dictionary<string, object?>
        {
            [HierarchyFields.Type] = "task",
            ["title"] = "A",
            [LeaseFields.ClaimedBy] = holder,
            [LeaseFields.Expires] = DateTimeOffset.UtcNow.AddHours(1).ToString("O"),
        };
        if (parent is not null) fields[HierarchyFields.Parent] = parent;
        (await _store.Seed(new ItemSnapshot("A", "working", fields, 0), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task TC_R_a_holder_releases_a_blocked_item_and_the_lease_is_cleared()
    {
        await Seed("GONE");

        var r = await Run("dev-1", "{}", "release");

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        var item = (await _store.Get("A", Ct))!;
        item.State.ShouldBe("backlog");
        item.Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBeNull();
    }

    [Fact]
    public async Task TC_R_release_is_the_resolved_trigger_even_when_the_caller_omits_it_only_if_it_is_the_sole_move()
    {
        await Seed("GONE");

        var r = await Run("dev-1", "{}", null);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldNotBe("illegal-child");
    }

    [Fact]
    public async Task TC_R_any_other_move_on_a_blocked_item_is_refused_with_the_finding_and_writes_nothing()
    {
        await Seed("GONE");

        var r = await Run("dev-1", "{}", "finish");

        r.IsOk.ShouldBeFalse();
        r.Violations.Select(v => v.Code).ShouldContain("illegal-child");
        (await _store.Get("A", Ct))!.State.ShouldBe("working");
    }

    [Fact]
    public async Task TC_R_a_non_holder_cannot_release_a_blocked_item()
    {
        await Seed("GONE", holder: "dev-2");

        var r = await Run("dev-1", "{}", "release");

        r.IsOk.ShouldBeFalse();
        (await _store.Get("A", Ct))!.Fields[LeaseFields.ClaimedBy].ShouldBe("dev-2");
    }

    [Fact]
    public async Task TC_R_release_with_output_is_refused_and_the_item_is_unchanged()
    {
        await Seed("GONE");

        var r = await Run("dev-1", """{"note":"x"}""", "release");

        r.IsOk.ShouldBeFalse();
        (await _store.Get("A", Ct))!.State.ShouldBe("working");
    }

    [Fact]
    public async Task TC_R_a_dry_run_release_of_a_blocked_item_previews_and_writes_nothing()
    {
        await Seed("GONE");

        var r = await Run("dev-1", "{}", "release", dryRun: true);

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        r.Value!.DryRun.ShouldBeTrue();
        (await _store.Get("A", Ct))!.State.ShouldBe("working");
    }

    [Fact]
    public async Task TC_R_release_of_an_unblocked_item_works_as_before()
    {
        await Seed(null);

        var r = await Run("dev-1", "{}", "release");

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        (await _store.Get("A", Ct))!.State.ShouldBe("backlog");
    }
}
