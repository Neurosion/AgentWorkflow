using AgentWorkflow.Domain.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Primitives;

public class ReportTests
{
    private static readonly Violation A = new(ViolationCode.LegacyUnparseable, "a", "X-1");
    private static readonly Violation B = new(ViolationCode.MigrationIncomplete, "b", "X-1");

    [Fact]
    public void Reconcile_report_empty_has_no_violations()
    {
        ReconcileReport.Empty.Blocking.ShouldBeEmpty();
        ReconcileReport.Empty.Warnings.ShouldBeEmpty();
        ReconcileReport.Empty.IsBlocking.ShouldBeFalse();
    }

    [Fact]
    public void Reconcile_report_blocks_iff_any_blocking()
    {
        new ReconcileReport([A], []).IsBlocking.ShouldBeTrue();
        new ReconcileReport([], [A]).IsBlocking.ShouldBeFalse();
    }

    [Fact]
    public void Reconcile_report_equality_is_by_violation_sequence()
    {
        new ReconcileReport([A, B], [A]).ShouldBe(new ReconcileReport([A, B], [A]));
        new ReconcileReport([A, B], [A]).GetHashCode().ShouldBe(new ReconcileReport([A, B], [A]).GetHashCode());
        new ReconcileReport([A, B], []).ShouldNotBe(new ReconcileReport([B, A], []));
        new ReconcileReport([A], []).ShouldNotBe(new ReconcileReport([], [A]));
    }

    [Fact]
    public void Reconcile_report_does_not_alias_callers_lists()
    {
        var blocking = new List<Violation> { A };
        var report = new ReconcileReport(blocking, []);

        blocking.Add(B);

        report.Blocking.ShouldBe([A]);
    }

    [Fact]
    public void Reconcile_report_rejects_null_lists()
    {
        Should.Throw<ArgumentNullException>(() => new ReconcileReport(null!, []));
        Should.Throw<ArgumentNullException>(() => new ReconcileReport([], null!));
    }
}
