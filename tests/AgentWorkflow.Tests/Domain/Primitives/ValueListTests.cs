using AgentWorkflow.Domain.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Primitives;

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
    public void Equal_file_scopes_and_failures_hash_equal()
    {
        var violation = new Violation(ViolationCode.Rejected, "x", null);

        new FileScope(["a/**", "b/**"]).ShouldNotBe(new FileScope(["b/**", "a/**"]));
        Outcome.Fail<int>(violation).GetHashCode().ShouldBe(Outcome.Fail<int>(violation).GetHashCode());
    }
}
