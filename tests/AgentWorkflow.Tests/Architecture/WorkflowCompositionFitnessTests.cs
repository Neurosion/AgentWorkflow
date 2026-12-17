using System.Reflection;
using System.Text.RegularExpressions;
using AgentWorkflow.Mcp.Composition;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Shouldly;
using AgentWorkflow.Composition;

namespace AgentWorkflow.Tests.Architecture;

// The wiring the CLI hosts share names no MCP SDK type, so it can leave the MCP host without untangling.
public class WorkflowCompositionFitnessTests
{
    private const string Composition = "src/AgentWorkflow.Composition";
    private const string CliHostsDir = "src/AgentWorkflow.Cli/Hosting";
    private static readonly string[] SharedFiles = ["WorkflowComposition.cs", "IdentityOptions.cs"];
    private static readonly string[] SharedTypes =
        ["WorkflowComposition", "IdentityMode", "IdentityOptions", "IdentityOptionsValidator", "IdentityOptionsAdopter", "IIdentitySigner", "IdentityClaims", "IdentityOptionsExtensions"];

    // Hosts with no MCP surface: they compose through the shared method only.
    private static readonly string[] CliHosts = ["RunHost.cs", "DashboardHost.cs", "HookHost.cs", "ImproveHost.cs"];

    private static readonly Assembly[] McpSdk = [typeof(CallToolRequestParams).Assembly, typeof(McpServerTool).Assembly, typeof(IMcpServerBuilder).Assembly];

    private static string Source(string file) => File.ReadAllText(Path.Combine(SourceTree.Root, Composition, file));

    private static string HostSource(string file) => File.ReadAllText(Path.Combine(SourceTree.Root, CliHostsDir, file));

    // The SDK's namespace, its Mcp-named types, and the extension methods it puts in Microsoft.Extensions namespaces,
    // which compile without any ModelContextProtocol using.
    private static IEnumerable<string> SdkNames() =>
        McpSdk.SelectMany(a => a.GetExportedTypes())
            .SelectMany(t => t.Name.Contains("Mcp", StringComparison.Ordinal) || t.Namespace?.StartsWith("Microsoft.Extensions", StringComparison.Ordinal) == true
                ? [t.Name.Split('`')[0], .. t.Namespace?.StartsWith("Microsoft.Extensions", StringComparison.Ordinal) == true
                    ? t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Select(m => m.Name)
                    : []]
                : Enumerable.Empty<string>())
            .Append("ModelContextProtocol")
            .Distinct();

    private static Type Shared(string name) =>
        typeof(WorkflowComposition).Assembly.GetType($"{typeof(WorkflowComposition).Namespace}.{name}", throwOnError: true)!;

    private static IEnumerable<Type> Signature(MemberInfo member) => member switch
    {
        MethodInfo m => [m.ReturnType, .. m.GetParameters().Select(p => p.ParameterType)],
        ConstructorInfo c => c.GetParameters().Select(p => p.ParameterType),
        PropertyInfo p => [p.PropertyType],
        FieldInfo f => [f.FieldType],
        _ => [],
    };

    private static bool NamesSdk(MemberInfo member) =>
        Signature(member).Any(t => McpSdk.Contains(t.Assembly) || (t.IsGenericType && t.GetGenericArguments().Any(g => McpSdk.Contains(g.Assembly))));

    private const BindingFlags AllMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    [Fact]
    public void The_shared_sources_name_no_MCP_SDK_type()
    {
        var names = SdkNames().ToList();

        var offenders = SharedFiles.SelectMany(f => names.Where(n => Regex.IsMatch(Source(f), $@"\b{Regex.Escape(n)}\b")).Select(n => $"{f}: {n}"));

        offenders.ShouldBeEmpty();
    }

    [Fact]
    public void The_shared_types_have_no_member_over_an_MCP_SDK_type()
    {
        var offenders = SharedTypes.Select(Shared)
            .SelectMany(t => t.GetMembers(AllMembers).Where(NamesSdk).Select(m => $"{t.Name}.{m.Name}"));

        offenders.ShouldBeEmpty();
    }

    [Fact]
    public void No_identity_member_names_an_MCP_type()
    {
        typeof(IIdentitySource).GetMembers(AllMembers).Where(NamesSdk).Select(m => m.Name).ShouldBeEmpty();
        typeof(IIdentitySource).GetMethod(nameof(IIdentitySource.Resolve))!.GetParameters().Single().ParameterType.ShouldBe(typeof(string));
    }

    [Fact]
    public void Hosts_without_an_MCP_surface_compose_through_the_shared_method()
    {
        foreach (var host in CliHosts)
        {
            var source = HostSource(host);
            source.ShouldContain($".{nameof(WorkflowComposition.AddAgentWorkflowServices)}(", customMessage: host);
            source.ShouldNotContain($".{nameof(ServerComposition.AddAgentWorkflowServer)}(", customMessage: host);
        }
    }
}
