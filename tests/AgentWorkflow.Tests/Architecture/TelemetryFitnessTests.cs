using System.Reflection;
using System.Text.RegularExpressions;
using AgentWorkflow.Application.Telemetry;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Core call telemetry has one emitter (the tool layer) and one place for its names. A host adds extras of its own
// in its own namespace and never touches a core instrument.
public partial class TelemetryFitnessTests
{
    private const string Tool = "src/AgentWorkflow.Application/Telemetry/";
    private const string Names = "src/AgentWorkflow.Application/Telemetry/TelemetryNames.cs";

    // Host extras: the only files outside the tool layer that may create an instrument, and the namespace each may use.
    private static readonly Dictionary<string, string> Extras = new()
    {
        ["src/AgentWorkflow.Mcp/Composition/McpCallMetrics.cs"] = "TelemetryNames.Mcp.",
        ["src/AgentWorkflow.Cli/Telemetry/CliHostMetrics.cs"] = "TelemetryNames.Cli.",
        ["src/AgentWorkflow.Cli/Agents/Run/LaunchTelemetryRunLog.cs"] = "TelemetryNames.Run.",
    };

    [GeneratedRegex(@"new\s+Meter\s*\(|new\s+ActivitySource\s*\(|\.\s*Create(Counter|Histogram|ObservableGauge|ObservableCounter|ObservableUpDownCounter|UpDownCounter|Gauge)\b|\.\s*StartActivity\s*\(")]
    private static partial Regex Instrumentation();

    [GeneratedRegex(@"\.\s*Create\w+\s*(<[^>]*>)?\s*\(\s*(?<name>[\w.]+)")]
    private static partial Regex InstrumentName();

    [GeneratedRegex("\"aw[._]")]
    private static partial Regex AwLiteral();

    private static IEnumerable<(string Path, string Text)> Sources() =>
        new[] { "AgentWorkflow.Core", "AgentWorkflow.Application", "AgentWorkflow.Stores", "AgentWorkflow.Composition", "AgentWorkflow.Mcp", "AgentWorkflow.Cli" }
            .SelectMany(SourceTree.CSharpFiles)
            .Select(f => (Path.GetRelativePath(SourceTree.Root, f).Replace(Path.DirectorySeparatorChar, '/'), File.ReadAllText(f)));

    [Fact]
    public void Only_the_tool_layer_and_the_declared_host_extras_create_instruments_or_spans() =>
        Sources().Where(s => !s.Path.StartsWith(Tool, StringComparison.Ordinal) && !Extras.ContainsKey(s.Path) && Instrumentation().IsMatch(s.Text))
            .Select(s => s.Path).ShouldBeEmpty();

    [Fact]
    public void The_scan_sees_each_declared_host_extra()
    {
        var found = Sources().Where(s => Extras.ContainsKey(s.Path) && Instrumentation().IsMatch(s.Text)).Select(s => s.Path).Order();
        found.ShouldBe([.. Extras.Keys.Order()]);
    }

    [Fact]
    public void A_host_extra_names_its_instruments_only_in_its_own_namespace_and_never_records_a_core_call()
    {
        foreach (var (path, prefix) in Extras)
        {
            var text = Sources().Single(s => s.Path == path).Text;
            var names = InstrumentName().Matches(text).Select(m => m.Groups["name"].Value).Where(n => n.StartsWith("TelemetryNames", StringComparison.Ordinal)).ToList();
            names.ShouldNotBeEmpty(path);
            names.ShouldAllBe(n => n.StartsWith(prefix, StringComparison.Ordinal), path);
            text.ShouldNotContain("TelemetryNames.Core.", customMessage: path);
            text.ShouldNotContain("CoreTelemetry.Record(", customMessage: path);
        }
    }

    [Fact]
    public void Core_instruments_and_the_core_recorder_are_named_only_in_the_tool_layer() =>
        Sources().Where(s => !s.Path.StartsWith(Tool, StringComparison.Ordinal) && (s.Text.Contains("TelemetryNames.Core.", StringComparison.Ordinal) || s.Text.Contains("CoreTelemetry.Record(", StringComparison.Ordinal)))
            .Select(s => s.Path).ShouldBeEmpty();

    [Fact]
    public void No_metric_span_or_resource_name_is_spelled_outside_the_central_names_file() =>
        Sources().Where(s => s.Path != Names && AwLiteral().IsMatch(s.Text)).Select(s => s.Path).ShouldBeEmpty();

    [Fact]
    public void Tag_names_are_not_spelled_in_telemetry_code()
    {
        var tags = typeof(TelemetryNames.Tags).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToList();
        var literal = new Regex("\"(" + string.Join("|", tags) + ")\"");
        Sources()
            .Where(s => (s.Path.StartsWith(Tool, StringComparison.Ordinal) && Path.GetFileName(s.Path) is "CoreTelemetry.cs" or "RecordedFlows.cs" or "OtelCallLog.cs" or "OtelTransitionLog.cs" or "OtelWorkflowGauges.cs") || Extras.ContainsKey(s.Path))
            .Where(s => literal.IsMatch(s.Text))
            .Select(s => s.Path).ShouldBeEmpty();
    }

    [Fact]
    public void Instrument_names_are_unique_and_each_host_namespace_has_its_prefix()
    {
        string[] Values(Type type) => [.. type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!)];
        var all = new[] { typeof(TelemetryNames.Core), typeof(TelemetryNames.Mcp), typeof(TelemetryNames.Cli), typeof(TelemetryNames.Run) }.SelectMany(Values).ToList();
        all.Distinct().Count().ShouldBe(all.Count);
        Values(typeof(TelemetryNames.Mcp)).ShouldAllBe(n => n.StartsWith("aw.mcp.", StringComparison.Ordinal));
        Values(typeof(TelemetryNames.Cli)).ShouldAllBe(n => n.StartsWith("aw.cli.", StringComparison.Ordinal));
        Values(typeof(TelemetryNames.Run)).ShouldAllBe(n => n.StartsWith("aw.run.", StringComparison.Ordinal));
    }

    // Sinks with no producer stay silent, and tests that call a sink directly cannot show it.
    [Fact]
    public void Transitions_have_a_producer_besides_the_sinks() =>
        Sources().Where(s => s.Text.Contains("transitions.Record(", StringComparison.Ordinal)).Select(s => s.Path)
            .ShouldBe([Tool + "TransitionRecordingEngine.cs"]);

    [Fact]
    public void Every_host_names_itself_when_it_builds_the_shared_services()
    {
        var hosts = new[]
        {
            "src/AgentWorkflow.Mcp/Composition/ServerComposition.cs", "src/AgentWorkflow.Cli/Hosting/ToolHost.cs", "src/AgentWorkflow.Cli/Hosting/ImproveHost.cs",
            "src/AgentWorkflow.Cli/Hosting/RunHost.cs", "src/AgentWorkflow.Cli/Hosting/DashboardHost.cs", "src/AgentWorkflow.Cli/Hosting/HookHost.cs",
        };
        foreach (var host in hosts)
        {
            Sources().Single(s => s.Path == host).Text.ShouldContain("AddAgentWorkflowServices(TelemetryNames.Hosts.", customMessage: host);
        }
    }
}
