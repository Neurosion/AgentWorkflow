using System.Reflection;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Application.Tools;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// The run loop lives in the launcher (`aw run`), never in the server an agent talks to.
public class RunLoopFitnessTests
{
    private static IEnumerable<Type> ToolTypes() =>
        typeof(ToolAccess).Assembly.GetTypes().Where(t => t.GetCustomAttribute<ToolSetAttribute>() is not null);

    // Concrete types a tool type is built from, through public constructors, across the solution's own assemblies.
    private static HashSet<Type> Dependencies(IEnumerable<Type> roots)
    {
        var seen = new HashSet<Type>();
        var queue = new Queue<Type>(roots);
        while (queue.TryDequeue(out var type))
        {
            if (!seen.Add(type) || type.Assembly.GetName().Name?.StartsWith("AgentWorkflow", StringComparison.Ordinal) != true)
            {
                continue;
            }

            foreach (var parameter in type.GetConstructors().SelectMany(c => c.GetParameters()))
            {
                queue.Enqueue(parameter.ParameterType.IsGenericType ? parameter.ParameterType.GetGenericArguments()[0] : parameter.ParameterType);
            }
        }

        return seen;
    }

    // An agent can reach only tools; none of them can sign a credential.
    [Fact]
    public void No_mcp_tool_depends_on_the_token_minter()
    {
        var tools = ToolTypes().ToList();
        tools.Count.ShouldBeGreaterThan(5);

        var dependencies = Dependencies(tools);

        dependencies.ShouldNotContain(typeof(ITokenMinter));
        dependencies.Where(t => t.Name.Contains("Minter", StringComparison.Ordinal)).ShouldBeEmpty();
    }

    // Only the launcher host (`mint-token`) registers the minter; `run` signs with throwaway in-memory keys, so a server process has no signing path.
    [Fact]
    public void Only_the_mint_token_host_registers_token_minting()
    {
        var registering = new[] { "AgentWorkflow.Application", "AgentWorkflow.Composition", "AgentWorkflow.Mcp", "AgentWorkflow.Cli" }.SelectMany(SourceTree.CSharpFiles)
            .Where(f => File.ReadAllText(f).Contains(".AddTokenMinting(", StringComparison.Ordinal))
            .Select(f => Path.GetFileName(f))
            .Order();

        registering.ShouldBe(["MintTokenHost.cs"]);
    }

    // The server stays stateless: no tool or filter knows the run loop, and the Cli Orchestration holds nothing of the server.
    [Fact]
    public void No_mcp_tool_depends_on_the_run_loop()
    {
        var dependencies = Dependencies(ToolTypes());

        dependencies.Where(t => t.Namespace?.StartsWith("AgentWorkflow.Cli.Orchestration", StringComparison.Ordinal) == true).ShouldBeEmpty();
        dependencies.Where(t => t.Namespace?.StartsWith("AgentWorkflow.Cli.Agents", StringComparison.Ordinal) == true).ShouldBeEmpty();
    }

    // The run loop is process data free: it names no tool, so a new tool never needs a launcher change.
    [Fact]
    public void The_run_loop_names_no_mcp_tool()
    {
        var toolNames = ToolTypes()
            .SelectMany(t => t.GetMethods())
            .Select(m => m.GetCustomAttribute<ToolAttribute>()?.Name)
            .Where(n => n is not null)
            .Cast<string>()
            .ToList();
        toolNames.ShouldContain("claim_next");

        var running = SourceTree.CSharpFiles("AgentWorkflow.Cli")
            .Where(f => Path.GetRelativePath(SourceTree.ProjectDir("AgentWorkflow.Cli"), f).StartsWith("Orchestration" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .ToList();
        running.ShouldNotBeEmpty();

        running.SelectMany(f => toolNames.Where(n => File.ReadAllText(f).Contains($"\"{n}\"", StringComparison.Ordinal)).Select(n => $"{Path.GetFileName(f)}: \"{n}\""))
            .ShouldBeEmpty();
    }
}
