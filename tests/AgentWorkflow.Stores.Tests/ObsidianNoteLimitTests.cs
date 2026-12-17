using System.Text;
using Shouldly;
namespace AgentWorkflow.Stores.Tests;

// The one write gate: a note over ObsidianStoreModule.MaxNoteBytes UTF-8 bytes is refused with obsidian-note-too-large (Check, Create,
// Apply); Restore is not gated. Notes are built to an exact byte count by padding the body, which a move keeps verbatim.
public sealed class ObsidianNoteLimitTests : ObsidianRigBase
{
    private const int Max = ObsidianStoreModule.MaxNoteBytes;
    private const string Id = "AGENTWF-US-0001";
    private static string Path => $"{Folder}/{Id}.md";

    public static TheoryData<string> Mixes => new() { "a", "é", "中", "\U0001F600", "\"", "`", "\\", "\r\n", "\"中\\`" };

    private static string Seeded(string body) => $"---\nstate: s\nid: {Id}\n---\n{body}";

    // A body of exactly `bytes` UTF-8 bytes made of `unit`, filled up with 'a'.
    private static string Body(string unit, int bytes)
    {
        var unitBytes = Encoding.UTF8.GetByteCount(unit);
        var body = new StringBuilder();
        for (var i = 0; i < bytes / unitBytes; i++) body.Append(unit);
        body.Append('a', bytes % unitBytes);
        return body.ToString();
    }

    private static int Bytes(string? text) => Encoding.UTF8.GetByteCount(text!);

    // Bytes the note gains from a state change, so a body can be sized to make the moved note an exact size.
    private async Task<int> MoveOverhead(string unit)
    {
        var (store, runner) = NewStore();
        runner.Edit(Path, Seeded(Body(unit, 100)));
        var moved = await store.Apply(Id, (await store.Get(Id, Ct))!.Token, [new SetState("t")], Ct);
        moved.IsOk.ShouldBeTrue(moved.Violation?.Message);
        return Bytes(runner.Note(Path)) - 100;
    }

    private async Task<(ObsidianStore Store, JintObsidianRunner Runner, string Body)> NoteMovedTo(string unit, int movedBytes)
    {
        var (store, runner) = NewStore();
        var body = Body(unit, movedBytes - await MoveOverhead(unit));
        runner.Edit(Path, Seeded(body));
        return (store, runner, body);
    }

    private static async Task<Outcome<ItemSnapshot>> Move(ObsidianStore store) =>
        await store.Apply(Id, (await store.Get(Id, Ct))!.Token, [new SetState("t")], Ct);

    [Fact]
    public async Task L1_a_70_KiB_note_moves()
    {
        var (store, _, _) = await NoteMovedTo("\"éa", 70 * 1024);

        var moved = await Move(store);

        moved.IsOk.ShouldBeTrue(moved.Violation?.Message);
        moved.Value!.State.ShouldBe("t");
    }

    [Theory]
    [MemberData(nameof(Mixes))]
    public async Task L2_a_note_with_a_body_padded_to_exactly_256_KiB_moves(string unit)
    {
        var (store, runner, body) = await NoteMovedTo(unit, Max);

        var moved = await Move(store);

        moved.IsOk.ShouldBeTrue(moved.Violation?.Message);
        var note = runner.Note(Path)!;
        Bytes(note).ShouldBe(Max);
        note.EndsWith(body, StringComparison.Ordinal).ShouldBeTrue();
        (await store.Get(Id, Ct))!.State.ShouldBe("t");
    }

    [Theory]
    [MemberData(nameof(Mixes))]
    public async Task L8_a_note_one_byte_over_is_refused_and_nothing_is_written(string unit)
    {
        var (store, runner, _) = await NoteMovedTo(unit, Max + 1);
        var before = runner.Note(Path);
        var codes = runner.Codes.Count;

        var moved = await Move(store);

        moved.Violation!.Code.ShouldBe("obsidian-note-too-large");
        moved.Violation.Message.ShouldBe($"Item '{Id}': note is {Max + 1} bytes (UTF-8), max {Max} (256 KiB).");
        runner.Note(Path).ShouldBe(before);
        runner.Codes.Skip(codes).ShouldNotContain(c => c.Contains("vault.process") || c.Contains("modify"));
    }

    [Fact]
    public async Task L2_a_create_with_exactly_256_KiB_succeeds_and_one_byte_more_leaves_no_note()
    {
        var (store, runner) = NewStore();
        var fits = new ItemSnapshot(Id, "s", Dict(("big", "x")), 0);
        var overhead = Bytes((await store.Create(fits, Ct)).IsOk ? runner.Note(Path) : null) - 1;
        runner.Remove(Path);

        var exact = await store.Create(fits with { Fields = Dict(("big", new string('x', Max - overhead))) }, Ct);
        runner.Remove(Path);
        var over = await store.Create(fits with { Fields = Dict(("big", new string('x', Max - overhead + 1))) }, Ct);

        exact.IsOk.ShouldBeTrue(exact.Violation?.Message);
        over.Violation!.Code.ShouldBe("obsidian-note-too-large");
        runner.Paths.ShouldNotContain(Path);
    }

    // Note size after Create (and, when `move`, after a state change) of an item whose "big" part holds `value`.
    private async Task<int> NoteBytes(string value, bool move)
    {
        var (store, runner) = NewStore();
        var created = await store.Create(new ItemSnapshot(Id, "s", Dict(("big", value)), 0), Ct);
        created.IsOk.ShouldBeTrue(created.Violation?.Message);
        if (move) (await Move(store)).IsOk.ShouldBeTrue();
        return Bytes(runner.Note(Path));
    }

    // A "big" part value of `unit`s (padded with 'a') that makes the note exactly `target` bytes; found by measuring, so escaping is accounted for.
    private async Task<string> PartSizedTo(string unit, int target, bool move)
    {
        var ten = await NoteBytes(string.Concat(Enumerable.Repeat(unit, 10)), move);
        var perUnit = (await NoteBytes(string.Concat(Enumerable.Repeat(unit, 20)), move) - ten) / 10;
        var floor = ten - 10 * perUnit;
        var count = (target - floor) / perUnit;
        var value = string.Concat(Enumerable.Repeat(unit, count));
        value += new string('a', target - floor - count * perUnit);
        (await NoteBytes(value, move)).ShouldBe(target, "calibration");
        return value;
    }

    [Theory]
    [MemberData(nameof(Mixes))]
    public async Task L6_a_part_in_a_note_of_exactly_256_KiB_is_created_and_read_back_identical(string unit)
    {
        var value = await PartSizedTo(unit, Max, move: false);
        var (store, runner) = NewStore();

        var created = await store.Create(new ItemSnapshot(Id, "s", Dict(("big", value)), 0), Ct);
        var read = await store.Get(Id, Ct);

        created.IsOk.ShouldBeTrue(created.Violation?.Message);
        Bytes(runner.Note(Path)).ShouldBe(Max);
        ((string)read!.Fields["big"]!).ShouldBe(value);
    }

    [Theory]
    [MemberData(nameof(Mixes))]
    public async Task L7_a_part_in_a_note_that_moves_to_exactly_256_KiB_reads_back_identical(string unit)
    {
        var value = await PartSizedTo(unit, Max, move: true);
        var (store, runner) = NewStore();
        (await store.Create(new ItemSnapshot(Id, "s", Dict(("big", value)), 0), Ct)).IsOk.ShouldBeTrue();

        var moved = await Move(store);
        var read = await store.Get(Id, Ct);

        moved.IsOk.ShouldBeTrue(moved.Violation?.Message);
        Bytes(runner.Note(Path)).ShouldBe(Max);
        read!.State.ShouldBe("t");
        ((string)read.Fields["big"]!).ShouldBe(value);
        ((string)moved.Value!.Fields["big"]!).ShouldBe(value);
    }

    [Fact]
    public async Task L5_an_item_growing_by_successive_moves_never_hits_the_limit_below_262000_bytes()
    {
        const int step = 16 * 1024, ceiling = 262_000;
        var (store, runner) = NewStore();
        var part = new string('x', 4 * 1024);
        var seeded = await store.Create(new ItemSnapshot(Id, "s", Dict(("big", part)), 0), Ct);
        seeded.IsOk.ShouldBeTrue(seeded.Violation?.Message);
        var moves = 0;

        while (Bytes(runner.Note(Path)) < ceiling)
        {
            var size = Bytes(runner.Note(Path));
            part += new string('x', Math.Min(step, ceiling - size));
            var token = (await store.Get(Id, Ct))!.Token;
            var moved = await store.Apply(Id, token, [new SetField("big", part)], Ct);
            moved.IsOk.ShouldBeTrue($"move {++moves}: {moved.Violation?.Message}");
        }

        moves.ShouldBeGreaterThan(10);
        Bytes(runner.Note(Path)).ShouldBeInRange(ceiling, Max);
        ((string)(await store.Get(Id, Ct))!.Fields["big"]!).ShouldBe(part);
    }

    [Fact]
    public async Task L10_the_limit_counts_bytes_not_chars()
    {
        // 3-byte chars: fewer than 262,144 chars but more than 262,144 bytes.
        var (store, _, _) = await NoteMovedTo("中", Max + 2);
        var moved = await Move(store);

        moved.Violation!.Code.ShouldBe("obsidian-note-too-large");
    }

    [Fact]
    public async Task L11_check_measures_the_note_apply_writes_and_refuses_before_any_transport_call()
    {
        var (store, runner, _) = await NoteMovedTo("a", Max + 1);
        var token = (await store.Get(Id, Ct))!.Token;
        var calls = runner.Codes.Count;
        var step = new PlannedStep(Id, token, [new SetState("t")]);

        var refused = await store.Check(step, Ct);

        refused!.Code.ShouldBe("obsidian-note-too-large");
        runner.Codes.Count.ShouldBe(calls + 1); // the read of the current note only
        var (okStore, okRunner, _) = await NoteMovedTo("a", Max);
        (await okStore.Check(new PlannedStep(Id, (await okStore.Get(Id, Ct))!.Token, [new SetState("t")]), Ct)).ShouldBeNull();
        (await okStore.Apply(Id, (await okStore.Get(Id, Ct))!.Token, [new SetState("t")], Ct)).IsOk.ShouldBeTrue();
        Bytes(okRunner.Note(Path)).ShouldBe(Max);
    }

    [Fact]
    public async Task L11_check_refuses_a_create_over_the_limit()
    {
        var (store, _) = NewStore();

        var refused = await store.Check(new PlannedStep(Id, 0, [new CreateItem(Id, "s", Dict(("big", new string('x', Max + 10))))]), Ct);

        refused!.Code.ShouldBe("obsidian-note-too-large");
    }

    [Fact]
    public async Task L13_L14_a_failed_write_changes_nothing_and_the_resubmit_applies_once()
    {
        var fail = true;
        var jint = new JintObsidianRunner();
        var runner = new FaultOnWrite(jint, () => fail);
        var store = ObsidianStore.OverCli(runner, new ObsidianStoreOptions(Folder), Clock);
        var body = Body("中", Max - await MoveOverhead("中"));
        jint.Edit(Path, Seeded(body));
        var before = jint.Note(Path);
        var token = (await store.Get(Id, Ct))!.Token;

        var failed = await store.Apply(Id, token, [new SetState("t")], Ct);
        fail = false;
        var retried = await store.Apply(Id, token, [new SetState("t")], Ct);
        var again = await store.Apply(Id, token, [new SetState("t")], Ct);

        failed.Violation!.Code.ShouldBe("obsidian-no-output");
        retried.IsOk.ShouldBeTrue(retried.Violation?.Message);
        again.Violation!.Code.ShouldBe("stale-token");
        before.ShouldNotBe(jint.Note(Path));
        jint.Note(Path)!.Split("state: t").Length.ShouldBe(2);
    }

    [Fact]
    public async Task L15_restore_is_not_gated()
    {
        var (store, runner, _) = await NoteMovedTo("a", Max + 500);
        var token = (await store.Get(Id, Ct))!.Token;

        var restored = await store.Restore(new ItemSnapshot(Id, "back", Dict(), 0), token, Ct);

        restored.IsOk.ShouldBeTrue(restored.Violation?.Message);
        runner.Note(Path)!.ShouldContain("state: back");
    }

    // Fails a write script (the one that swaps a note's text) while `armed` returns true.
    private sealed class FaultOnWrite(IObsidianRunner inner, Func<bool> armed) : IObsidianRunner
    {
        public Task<Outcome<string>> Eval(string code, CancellationToken ct = default) =>
            armed() && code.Contains("vault.process", StringComparison.Ordinal)
                ? Task.FromResult(Outcome<string>.Fail("obsidian-no-output", "Empty stdout."))
                : inner.Eval(code, ct);
    }
}
