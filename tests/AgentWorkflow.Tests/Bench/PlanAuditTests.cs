using AgentWorkflow.Bench;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using Shouldly;

namespace AgentWorkflow.Tests.Bench;

// The calls bench's plan audit (TC R2): it counts what the plan folders and the store hold after a submit run.
public sealed class PlanAuditTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateTempSubdirectory("aw-plan-audit").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Plan(string name, string folder = "plans")
    {
        var dir = Path.Combine(_root, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name), "{}");
    }

    [Fact]
    public void One_closed_marker_per_plan_and_nothing_else_is_clean()
    {
        Plan("p1.closed.json");
        Plan("p2.closed.json");

        PlanAudit.CountFiles(_root).ShouldBe((2, 0, 0));
    }

    [Fact]
    public void A_left_over_open_copy_is_counted_open()
    {
        Plan("p1.closed.json");
        Plan("p2.json");

        PlanAudit.CountFiles(_root).ShouldBe((1, 1, 0));
    }

    [Fact]
    public void A_tmp_file_is_counted_temp_and_not_open()
    {
        Plan("p1.json.tmp");
        Plan("p2.tmp");

        PlanAudit.CountFiles(_root).ShouldBe((0, 0, 2));
    }

    [Fact]
    public void A_missing_closed_marker_shows_as_fewer_closed_than_submits()
    {
        Plan("p1.closed.json");

        PlanAudit.CountFiles(_root).Closed.ShouldBeLessThan(2);
    }

    [Fact]
    public void Other_files_and_non_plan_folders_are_ignored_and_nested_plan_folders_are_counted()
    {
        Plan("notes.txt");
        Plan("x.closed.json", folder: "other");
        Plan("a.closed.json", folder: Path.Combine("sub", "plans"));

        PlanAudit.CountFiles(_root).ShouldBe((1, 0, 0));
    }

    [Fact]
    public void A_missing_store_root_counts_zero()
    {
        PlanAudit.CountFiles(Path.Combine(_root, "absent")).ShouldBe((0, 0, 0));
    }

    private async Task<FileStateStore> StoreWith(params (string Id, string State)[] items)
    {
        var store = new FileStateStore(Path.Combine(_root, "items"));
        foreach (var (id, state) in items)
            (await store.Seed(new ItemSnapshot(id, state, new Dictionary<string, object?> { [HierarchyFields.Type] = "task" }, 0), Ct)).IsOk.ShouldBeTrue();
        return store;
    }

    [Fact]
    public async Task A_reported_state_that_differs_from_the_stored_state_is_a_mismatch()
    {
        var store = await StoreWith(("A", "done"), ("B", "working"));
        var calls = new[]
        {
            new CallRecord("submit", "A", "ok", "done"),
            new CallRecord("submit", "B", "ok", "done"),
        };

        (await PlanAudit.StateMismatchesAsync(store, calls)).ShouldBe(1);
    }

    [Fact]
    public async Task A_reported_item_missing_from_the_store_is_a_mismatch()
    {
        var store = await StoreWith();

        (await PlanAudit.StateMismatchesAsync(store, [new CallRecord("submit", "GONE", "ok", "done")])).ShouldBe(1);
    }

    [Fact]
    public async Task Refused_internal_error_and_non_submit_calls_are_not_checked()
    {
        var store = await StoreWith(("A", "working"));
        var calls = new[]
        {
            new CallRecord("submit", "A", "refused", "plan-contended"),
            new CallRecord("submit", "A", "internal-error", "boom"),
            new CallRecord("claim_next", "A", "ok", "done"),
        };

        (await PlanAudit.StateMismatchesAsync(store, calls)).ShouldBe(0);
    }

    [Fact]
    public async Task Run_combines_the_file_counts_and_the_mismatches()
    {
        Plan("p1.closed.json");
        Plan("p2.json");
        Plan("p3.tmp");
        var store = await StoreWith(("A", "working"));

        var result = await PlanAudit.RunAsync(_root, store, [new CallRecord("submit", "A", "ok", "done")]);

        result.ShouldBe(new PlanAuditResult(Closed: 1, Open: 1, Temp: 1, StateMismatch: 1));
    }

    [Fact]
    public void The_csv_header_ends_with_the_audit_columns_in_order()
    {
        BenchRunner.CsvHeader.ShouldEndWith("internal_errors,refusals,closed,open,state_mismatch");
    }

    [Fact]
    public void A_call_record_survives_a_line_round_trip_and_flattens_line_breaks_in_the_detail()
    {
        var record = new CallRecord("submit", "A", "internal-error", "first\nsecond");

        var parsed = CallRecord.Parse(record.ToLine());

        parsed.ShouldBe(new CallRecord("submit", "A", "internal-error", "first second"));
    }
}
