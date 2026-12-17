using Shouldly;
namespace AgentWorkflow.Stores.Tests;

// AGENTWF-US-287: a link walk on the Obsidian store reads by id while it is short and lists the store once when it is long,
// so its eval count stays near one listing however many items it reaches.
public sealed class ObsidianWalkEvalTests : ObsidianRigBase
{
    private static string IdOf(int i) => $"AGENTWF-US-{i:D4}";

    private async Task<(ItemReads Reads, JintObsidianRunner Runner)> Chain(int notes)
    {
        var runner = new JintObsidianRunner();
        var store = ObsidianStore.OverCli(runner, new ObsidianStoreOptions(Folder), Clock);
        for (var i = 0; i < notes; i++)
            (await store.Create(new ItemSnapshot(IdOf(i), "s", new Dictionary<string, object?>(), 0), Ct)).IsOk.ShouldBeTrue();
        runner.Codes.Clear();
        return (new ItemReads(store), runner);
    }

    [Fact]
    public async Task A_short_walk_reads_by_id_and_never_lists()
    {
        var (reads, runner) = await Chain(30);

        for (var i = 0; i < ItemReads.ListingThreshold; i++) (await reads.Get(IdOf(i), Ct)).ShouldNotBeNull();

        runner.Codes.Count.ShouldBe(ItemReads.ListingThreshold);
        runner.Codes.ShouldNotContain(c => c.Contains("getMarkdownFiles"));
    }

    [Fact]
    public async Task A_walk_over_a_hundred_items_costs_the_threshold_plus_one_listing()
    {
        var (reads, runner) = await Chain(100);

        for (var i = 0; i < 100; i++) (await reads.Get(IdOf(i), Ct)).ShouldNotBeNull();
        (await reads.Get("AGENTWF-US-9999", Ct)).ShouldBeNull();

        runner.Codes.Count.ShouldBeLessThanOrEqualTo(ItemReads.ListingThreshold + 2);
    }
}
