using Shouldly;
namespace AgentWorkflow.Stores.Tests;

// ObsidianStore.Tokens (IItemTokenReader): the plan read-set verify in one eval, split only when the eval prints nothing.
public sealed class ObsidianTokensTests : ObsidianRigBase
{
    private static string IdOf(int i) => $"AGENTWF-US-{i:D4}";

    private (ObsidianStore Store, JintObsidianRunner Runner, List<string> Ids) Vault(int notes, Func<string, Outcome<string>?>? fault = null)
    {
        var runner = new JintObsidianRunner();
        var ids = Enumerable.Range(0, notes).Select(IdOf).ToList();
        foreach (var id in ids) runner.Edit($"{Folder}/{id}.md", $"---\nstate: s\nid: {id}\n---\n");
        IObsidianRunner transport = fault is null ? runner : new Faulting(runner, fault);
        return (ObsidianStore.OverCli(transport, new ObsidianStoreOptions(Folder), Clock), runner, ids);
    }

    private static async Task<Dictionary<string, long>> TokensByGet(ObsidianStore store, IEnumerable<string> ids)
    {
        var result = new Dictionary<string, long>();
        foreach (var id in ids) result[id] = (await store.Get(id, Ct))!.Token;
        return result;
    }

    [Fact]
    public async Task A_thousand_note_read_set_takes_one_eval()
    {
        var (store, runner, ids) = Vault(1000);
        var expected = await TokensByGet(store, ids);
        runner.Codes.Clear();

        var tokens = await store.Tokens(ids, Ct);

        runner.Codes.Count.ShouldBe(1);
        tokens.ShouldBe(expected, ignoreOrder: true);
    }

    [Fact]
    public async Task Missing_tombstoned_and_unsafe_ids_are_left_out()
    {
        var (store, runner, ids) = Vault(3);
        runner.Edit($"{Folder}/{ids[1]}.md", "");
        var expected = await TokensByGet(store, [ids[0], ids[2]]);

        var tokens = await store.Tokens([ids[0], ids[1], ids[2], "gone", "../x"], Ct);

        tokens.ShouldBe(expected, ignoreOrder: true);
    }

    [Fact]
    public async Task A_token_changes_with_the_note_text()
    {
        var (store, runner, ids) = Vault(1);
        var before = (await store.Tokens(ids, Ct))[ids[0]];
        runner.Edit($"{Folder}/{ids[0]}.md", "---\nstate: t\n---\n");

        var after = (await store.Tokens(ids, Ct))[ids[0]];

        after.ShouldNotBe(before);
        after.ShouldBe((await store.Get(ids[0], Ct))!.Token);
    }

    [Fact]
    public async Task An_eval_that_prints_nothing_is_split_and_retried()
    {
        var armed = false;
        var calls = 0;
        var (store, _, ids) = Vault(10, fault: c => armed && c.Contains("Promise.all") && ++calls == 1 ? Outcome<string>.Fail("obsidian-no-output", "Empty stdout.") : null);
        var expected = await TokensByGet(store, ids);
        armed = true;

        var tokens = await store.Tokens(ids, Ct);

        tokens.ShouldBe(expected, ignoreOrder: true);
        calls.ShouldBe(4);
    }

    [Fact]
    public async Task A_cli_that_prints_nothing_for_one_id_costs_two_launches_not_a_split_per_level()
    {
        var calls = 0;
        var (store, _, ids) = Vault(200, fault: c => c.Contains("Promise.all") ? Count(ref calls) : null);

        var thrown = await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Tokens(ids, Ct));

        thrown.Violation.Code.ShouldBe("obsidian-no-output");
        calls.ShouldBe(2);
    }

    private static Outcome<string> Count(ref int calls)
    {
        calls++;
        return Outcome<string>.Fail("obsidian-no-output", "Empty stdout.");
    }

    [Fact]
    public async Task Any_other_failure_throws_index_unavailable()
    {
        var (store, _, ids) = Vault(4, fault: _ => Outcome<string>.Fail("obsidian-unavailable", "timed out"));

        var thrown = await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Tokens(ids, Ct));

        thrown.Violation.Code.ShouldBe("obsidian-unavailable");
    }

    private sealed class Faulting(IObsidianRunner inner, Func<string, Outcome<string>?> fault) : IObsidianRunner
    {
        public Task<Outcome<string>> Eval(string code, CancellationToken ct = default) =>
            fault(code) is { } reply ? Task.FromResult(reply) : inner.Eval(code, ct);
    }
}
