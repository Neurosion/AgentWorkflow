using AgentWorkflow.Domain.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Primitives;

public class VersionedTests
{
    private static readonly ConcurrencyToken V1 = new("v1");

    [Fact]
    public void Carries_value_and_token()
    {
        var sut = new Versioned<string>("item", V1);

        sut.Value.ShouldBe("item");
        sut.Token.ShouldBe(V1);
    }

    [Fact]
    public void Token_required() =>
        Should.Throw<ArgumentNullException>(() => new Versioned<string>("item", null!));

    [Fact]
    public void Store_report_defaults_to_empty_never_null()
    {
        new Versioned<string>("item", V1).Store.ShouldBe(ReconcileReport.Empty);
        new Versioned<string>("item", V1, null).Store.ShouldBe(ReconcileReport.Empty);
    }

    [Fact]
    public void Carries_store_report()
    {
        var report = new ReconcileReport([], [new Violation(ViolationCode.LegacyFormat, "legacy", "X-1")]);

        new Versioned<string>("item", V1, report).Store.ShouldBe(report);
    }
}
