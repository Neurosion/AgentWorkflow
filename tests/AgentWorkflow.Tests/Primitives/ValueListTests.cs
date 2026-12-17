using FileScope = AgentWorkflow.Application.Primitives.FileScope;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Application.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Primitives;

public class ValueListTests
{
    private static ValueList<string> L(params string[] items) => ValueList<string>.From(items);

    [Fact]
    public void Equality_is_order_sensitive_with_matching_hash()
    {
        L("a", "b").ShouldBe(L("a", "b"));
        L("a", "b").GetHashCode().ShouldBe(L("a", "b").GetHashCode());
        L("a", "b").ShouldNotBe(L("b", "a"));
        L("a").ShouldNotBe(L("a", "a"));
        L("a").ShouldNotBe(L("A"));
    }

    [Fact]
    public void Does_not_alias_callers_list()
    {
        var source = new List<string> { "a" };
        var list = ValueList<string>.From(source);

        source.Add("b");

        list.ShouldBe(["a"]);
    }

    [Fact]
    public void Null_source_rejected() =>
        Should.Throw<ArgumentNullException>(() => ValueList<string>.From(null!));

    [Fact]
    public void Owning_records_compare_lists_by_value_and_order()
    {
        var violation = new Violation(ViolationCode.Rejected, "x", null);

        new FileScope(["a/**", "b/**"]).ShouldBe(new FileScope(["a/**", "b/**"]));
        new FileScope(["a/**", "b/**"]).GetHashCode().ShouldBe(new FileScope(["a/**", "b/**"]).GetHashCode());
        new FileScope(["a/**", "b/**"]).ShouldNotBe(new FileScope(["b/**", "a/**"]));
        Outcome.Fail<int>(violation).ShouldBe(Outcome.Fail<int>(violation));
        Outcome.Fail<int>(violation).GetHashCode().ShouldBe(Outcome.Fail<int>(violation).GetHashCode());
    }
}
