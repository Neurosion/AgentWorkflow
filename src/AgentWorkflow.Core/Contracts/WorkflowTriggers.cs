namespace AgentWorkflow.Core.Contracts;

// Trigger names the engine gives a meaning to. A workflow opts in by declaring a move with the name.
public static class WorkflowTriggers
{
    // Hands a held item back: the holder's lease is released. The claim refusal hint names it only where the workflow declares it.
    public const string Release = "release";
}
