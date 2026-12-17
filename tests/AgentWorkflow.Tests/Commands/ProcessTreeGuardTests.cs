using AgentWorkflow.Application.Commands;
using Shouldly;

namespace AgentWorkflow.Tests.Commands;

// KillAll is process-wide: it kills every live child, including other tests' (the CLI adapter tests).
// Alone in a non-parallel collection, nothing else runs while it fires.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessTreeGuardCollection
{
    public const string Name = "Process tree guard (serial)";
}

[Collection(ProcessTreeGuardCollection.Name)]
public class ProcessTreeGuardTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_started_child_is_killed_when_this_process_exits()
    {
        await using var process = new StreamingProcessRunner().Start(StreamingProcessRunnerTests.Pwsh("'up'; Start-Sleep -Seconds 300"), Ct);
        await process.Lines.FirstAsync(Ct);

        // What the ProcessExit hook runs.
        ProcessTreeGuard.KillAll();

        (await process.Completion.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Cancelled.ShouldBeFalse();
        process.Completion.IsCompletedSuccessfully.ShouldBeTrue();
    }
}
