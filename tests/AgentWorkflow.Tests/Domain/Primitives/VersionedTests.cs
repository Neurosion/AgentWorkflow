using AgentWorkflow.Domain.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Primitives;

public class VersionedTests
{
    [Fact]
    public void Carries_value_and_token()
    {
        var sut = new Versioned<string>("item", new ConcurrencyToken("v1"));

        sut.Value.ShouldBe("item");
        sut.Token.ShouldBe(new ConcurrencyToken("v1"));
    }

    [Fact]
    public void Token_required() =>
        Should.Throw<ArgumentNullException>(() => new Versioned<string>("item", null!));
}
