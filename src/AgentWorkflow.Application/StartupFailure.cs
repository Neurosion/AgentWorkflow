using Microsoft.Extensions.Options;

namespace AgentWorkflow.Application;

// Bad configuration is the user's to fix: print the validation messages, not a stack trace.
// ValidateOnStart reports several failures at once as an AggregateException.
public static class StartupFailure
{
    public static IReadOnlyList<string> Messages(Exception e) => e switch
    {
        OptionsValidationException o => [o.Message],
        FileNotFoundException f => [f.Message],
        AggregateException a when a.InnerExceptions.Count > 0 && a.InnerExceptions.All(i => Messages(i).Count > 0) => [.. a.InnerExceptions.SelectMany(Messages)],
        _ => [],
    };
}
