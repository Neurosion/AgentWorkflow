using Shouldly;
namespace AgentWorkflow.Core.Tests;

public class Smoke
{
    [Fact]
    public void Builds() => new Outcome<int>.Ok(1).IsOk.ShouldBeTrue();
}
