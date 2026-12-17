using AgentWorkflow.Tests.Architecture;

namespace AgentWorkflow.Tests;

public static class TestFixtures
{
    // Workflow and schema files the tests load, kept beside the tests; the shipped samples are under samples/.
    public static readonly string Dir = Path.Combine(SourceTree.Root, "tests", "AgentWorkflow.Tests", "Fixtures");
}
