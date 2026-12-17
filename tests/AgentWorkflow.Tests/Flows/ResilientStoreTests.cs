using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using Shouldly;

namespace AgentWorkflow.Tests.Flows;

// AGENTWF-US-318: ResilientStore forwards Search, so the unreadable list survives the wrapper.
public sealed class ResilientStoreSearchTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-resilient").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Search_keeps_the_unreadable_items_the_store_found()
    {
        var files = new FileStateStore(_dir);
        (await files.Create(new ItemSnapshot("good", "open", new Dictionary<string, object?>(), 0), Ct)).IsOk.ShouldBeTrue();
        File.WriteAllText(Path.Combine(_dir, "bad.json"), "not json");
        var store = ResilientStore.Wrap(files, new FireRetryOptions());

        var result = await store.Search(new ItemFilter(), Ct);

        result.Items.Select(i => i.Id).ShouldBe(["good"]);
        result.Unreadable.ShouldHaveSingleItem().Target.ShouldBe("bad");
        (await store.Fetch("bad", Ct)).Violation!.Code.ShouldBe("corrupt-item");
    }
}
