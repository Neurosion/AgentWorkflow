using AgentWorkflow.Core.Planning;

using Shouldly;

namespace AgentWorkflow.Stores.Tests;

// The plan-close race of US-321 on Windows: another process sweeps a closed marker while this one still has it open.
// These tests pin what FilePlanLog does today, so the fix task flips the asserts it changes.
public sealed class FilePlanLogRaceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aw-planrace-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static Plan EmptyPlan(string id) => new(id, [], [], [], [], [], []);

    private async Task<string> ClosedMarkerAsync(FilePlanLog log, string id)
    {
        var plan = EmptyPlan(id);
        (await log.Begin(id, plan, plan, plan, Ct)).IsOk.ShouldBeTrue();
        var open = Path.Combine(_dir, id + ".json");
        var marker = Path.Combine(_dir, id + ".closed.json");
        // A closed log another process has written but not yet swept: the name alone makes it a marker.
        File.Copy(open, marker);
        return marker;
    }

    // Mechanism seen in the 8-process bench (US-321): a closed marker another process is deleting or reading makes Windows deny the open
    // (UnauthorizedAccessException / IOException). The fix keeps fresh markers out of the sweep and retries the open.
    [Fact]
    public async Task A_fresh_marker_is_not_swept_so_no_reader_can_race_its_delete()
    {
        var log = new FilePlanLog(_dir);
        var marker = await ClosedMarkerAsync(log, "p-fresh");
        var other = EmptyPlan("p-trigger");
        (await log.Begin("p-trigger", other, other, other, Ct)).IsOk.ShouldBeTrue();

        (await log.Close("p-trigger", LogStatus.Committed, Ct)).IsOk.ShouldBeTrue();

        File.Exists(marker).ShouldBeTrue();
        (await log.Read("p-fresh", Ct)).Value.ShouldNotBeNull();
        (await log.OpenPlanIds(Ct)).Value.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_marker_older_than_the_sweep_age_is_swept_by_the_next_close()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var log = new FilePlanLog(_dir, TimeSpan.FromMinutes(1), clock);
        var marker = await ClosedMarkerAsync(log, "p-old");
        var other = EmptyPlan("p-trigger");
        (await log.Begin("p-trigger", other, other, other, Ct)).IsOk.ShouldBeTrue();
        clock.Advance(TimeSpan.FromMinutes(2));
        File.SetLastWriteTimeUtc(marker, clock.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(2));

        (await log.Close("p-trigger", LogStatus.Committed, Ct)).IsOk.ShouldBeTrue();

        Directory.EnumerateFiles(_dir, "p-old*").ShouldBeEmpty();
        (await log.Read("p-old", Ct)).Value.ShouldBeNull();
    }

    [Fact]
    public async Task A_marker_that_stays_locked_reads_as_plan_contended_not_an_exception()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "an exclusive handle denies a read on Windows only");
        var log = new FilePlanLog(_dir);
        var marker = await ClosedMarkerAsync(log, "p-locked");
        await using var holder = new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var read = await log.Read("p-locked", Ct);

        read.IsOk.ShouldBeFalse();
        read.Violation!.Code.ShouldBe("plan-contended");
    }

    // A directory where the closed marker belongs makes every rename of the closed copy fail on any OS; the clock jumps a minute per reading so the 30 s cap is spent at once.
    [Fact]
    public async Task A_close_that_cannot_write_its_marker_deletes_its_temp_file_and_is_not_a_lost_race()
    {
        var log = new FilePlanLog(_dir, clock: new JumpClock());
        var plan = EmptyPlan("p-stuck");
        (await log.Begin("p-stuck", plan, plan, plan, Ct)).IsOk.ShouldBeTrue();
        Directory.CreateDirectory(Path.Combine(_dir, "p-stuck.closed.json"));

        var closed = await log.Close("p-stuck", LogStatus.Committed, Ct);

        closed.IsOk.ShouldBeFalse();
        closed.Violation!.Code.ShouldBe(PlanCodes.LogBusy);
        PlanCodes.IsLostRace(closed.Violation).ShouldBeFalse();
        Directory.EnumerateFiles(_dir, "*.tmp").ShouldBeEmpty();
    }

    private sealed class JumpClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => _ticks += 60_000;
    }

    private sealed class StepClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
