using System.Globalization;
using Shouldly;
namespace AgentWorkflow.Stores.Tests;

// AGENTWF-US-271: lease expiry over the Obsidian store finds leased notes with one filtered script, and other servers' writes the
// metadata cache has not seen yet are neither missed nor overwritten.
public sealed class ObsidianLeaseExpiryTests : ObsidianRigBase
{
    private const string Yaml = """
        initial: ready
        states: [ready, claimed]
        actions:
          - name: claim
            from: ready
            on: { event: claim }
            roles: [dev]
            do:
              - { command: lease-take, inputs: { claimed-by: $actor, duration: 30m } }
              - { command: transition, inputs: { to: claimed } }
          - name: expire
            from: claimed
            on: { event: lease-expired }
            roles: [system]
            if: { command: lease-expired }
            do:
              - { command: lease-release }
              - { command: transition, inputs: { to: ready } }
        """;

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; } = now;
    }

    private static string Iso(DateTimeOffset t) => t.ToString("o", CultureInfo.InvariantCulture);

    private static Dispatcher Over(ObsidianStore store)
    {
        var loaded = new YamlDefinitionLoader([new HierarchyCommands(), new LeaseCommands(new FixedClock(T0))]).Load(Yaml);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Message);
        var engine = EngineRig.Create(store, loaded.Value!.Registry, loaded.Value.Actions, new EngineOptions(MaxSteps: 100));
        return new Dispatcher(engine, store);
    }

    private static int Finds(JintObsidianRunner runner) => runner.Codes.Count(c => c.Contains("getMarkdownFiles()", StringComparison.Ordinal));

    // The metadata cache still shows the note unleased; only the file stat has moved on.
    [Fact]
    public async Task An_expired_lease_another_server_wrote_unseen_by_the_cache_is_taken_back_with_one_find()
    {
        var (store, runner) = NewStore();
        for (var i = 0; i < 250; i++) await Seed(store, $"n{i:D3}", "ready");
        var held = await Seed(store, "t1", "claimed");
        runner.Index();
        var (other, _) = NewStore(runner: runner);
        runner.CacheLags = true;
        (await other.Apply("t1", held.Token,
            [new SetField(LeaseFields.ClaimedBy, "other-server"), new SetField(LeaseFields.Expires, Iso(T0.AddMinutes(-1)))], Ct)).IsOk.ShouldBeTrue();
        runner.Codes.Clear();

        var expiry = await Over(store).ExpireLeases(ct: Ct);

        expiry.Fired.ShouldBe(["t1"]);
        expiry.Failures.ShouldBeEmpty();
        Finds(runner).ShouldBe(1);
        (await store.Get("t1", Ct))!.State.ShouldBe("ready");
    }

    // Between the expiry's read of a past-due lease and its write, another server renews it: the write is refused and the renewal stands.
    [Fact]
    public async Task A_lease_another_server_renews_mid_expiry_is_not_expired()
    {
        var (store, runner) = NewStore();
        await Seed(store, "t1", "claimed", (LeaseFields.ClaimedBy, "other-server"), (LeaseFields.Expires, Iso(T0.AddMinutes(-1))));
        var path = $"{Folder}/t1.md";
        var renewal = runner.Note(path)!.Replace(Iso(T0.AddMinutes(-1)), Iso(T0.AddMinutes(30)), StringComparison.Ordinal);
        renewal.ShouldNotBe(runner.Note(path));
        var renewed = false;
        runner.Hook = (op, p) =>
        {
            if (renewed || op != "process" || p != path) return;
            renewed = true;
            runner.Edit(path, renewal);
        };

        var expiry = await Over(store).ExpireLeases(ct: Ct);
        runner.Hook = null;

        renewed.ShouldBeTrue();
        expiry.Fired.ShouldBeEmpty();
        var item = (await store.Get("t1", Ct))!;
        item.State.ShouldBe("claimed");
        item.Fields[LeaseFields.ClaimedBy].ShouldBe("other-server");
        item.Fields[LeaseFields.Expires].ShouldBe(Iso(T0.AddMinutes(30)));
    }
}
