using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class ItemIdsTests
{
    [Theory]
    [InlineData("US-1")]
    [InlineData("US-1.T2")]
    [InlineData("a_b")]
    public void Safe_ids_pass(string id) => ItemIds.IsSafe(id).ShouldBeTrue();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("a\b")]
    [InlineData("..")]
    [InlineData("a..b")]
    [InlineData("a b")]
    public void Unsafe_ids_fail(string? id) => ItemIds.IsSafe(id).ShouldBeFalse();

    [Fact]
    public void Length_cap_is_128()
    {
        ItemIds.IsSafe(new string('a', 128)).ShouldBeTrue();
        ItemIds.IsSafe(new string('a', 129)).ShouldBeFalse();
    }
}
