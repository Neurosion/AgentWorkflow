using AgentWorkflow.Domain.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Primitives;

public class ReportTests
{
    private static readonly Violation A = new(ViolationCode.LegacyUnparseable, "a", "X-1");
    private static readonly Violation B = new(ViolationCode.MigrationIncomplete, "b", "X-1");

    [Fact]
    public void Store_report_empty_has_no_violations()
    {
        StoreReport.Empty.Blocking.ShouldBeEmpty();
        StoreReport.Empty.Warnings.ShouldBeEmpty();
        StoreReport.Empty.IsBlocking.ShouldBeFalse();
    }

    [Fact]
    public void Store_report_blocks_iff_any_blocking()
    {
        new StoreReport([A], []).IsBlocking.ShouldBeTrue();
        new StoreReport([], [A]).IsBlocking.ShouldBeFalse();
    }

    [Fact]
    public void Store_report_equality_is_by_violation_sequence()
    {
        new StoreReport([A, B], []).ShouldBe(new StoreReport([A, B], []));
        new StoreReport([A, B], []).GetHashCode().ShouldBe(new StoreReport([A, B], []).GetHashCode());
        new StoreReport([A, B], []).ShouldNotBe(new StoreReport([B, A], []));
        new StoreReport([A], []).ShouldNotBe(new StoreReport([], [A]));
    }

    [Fact]
    public void Store_report_does_not_alias_callers_lists()
    {
        var warnings = new List<Violation> { A };
        var report = new StoreReport([], warnings);

        warnings.Add(B);

        report.Warnings.ShouldBe([A]);
    }

    [Fact]
    public void Store_report_rejects_null_lists()
    {
        Should.Throw<ArgumentNullException>(() => new StoreReport(null!, []));
        Should.Throw<ArgumentNullException>(() => new StoreReport([], null!));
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
