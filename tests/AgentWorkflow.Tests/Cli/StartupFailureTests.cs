using AgentWorkflow.Application;
using AgentWorkflow.Cli;
using Microsoft.Extensions.Options;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

public class StartupFailureTests
{
    [Fact]
    public void Several_validation_failures_become_one_message_each()
    {
        var failure = new AggregateException(new OptionsValidationException("a", typeof(string), ["no workflow"]), new OptionsValidationException("b", typeof(string), ["short secret"]));

        StartupFailure.Messages(failure).Count.ShouldBe(2);
    }

    [Fact]
    public void An_unexpected_failure_is_not_swallowed()
    {
        StartupFailure.Messages(new InvalidOperationException("bug")).ShouldBeEmpty();
        StartupFailure.Messages(new AggregateException(new InvalidOperationException("bug"))).ShouldBeEmpty();
    }
}
