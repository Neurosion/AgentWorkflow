using Shouldly;
namespace AgentWorkflow.Stores.Tests;

// The engine-owned `minted` map (part -> highest id number ever held) must survive a save and reload in the Obsidian store.
public sealed class MintedHighWaterStoreTests : ObsidianRigBase
{
    [Fact]
    public async Task Minted_reads_back_as_the_same_int_map()
    {
        var (store, _) = NewStore();
        var minted = Dict(("criteria", 4L), ("other", 7L));

        await Seed(store, "a", "new", ("title", "T"), (SystemParts.Minted, minted));

        var loaded = (await store.Get("a", Ct))!;
        var map = loaded.Fields[SystemParts.Minted].ShouldBeAssignableTo<IReadOnlyDictionary<string, object?>>()!;
        map["criteria"].ShouldBe(4L);
        map["other"].ShouldBe(7L);
        loaded.Fields["title"].ShouldBe("T");
    }
}
