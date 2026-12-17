using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Every time instrument and span attribute records seconds (OTel semantic conventions: unit `s`); code passes TimeSpan and converts
// only at record.
public partial class DurationUnitFitnessTests
{
    private static readonly string[] Projects = ["AgentWorkflow.Application", "AgentWorkflow.Composition", "AgentWorkflow.Mcp", "AgentWorkflow.Cli"];

    [GeneratedRegex(@"Create(Histogram|Counter)<double>\((?<args>[^;]*?)\);", RegexOptions.Singleline)]
    private static partial Regex DoubleInstrument();

    [GeneratedRegex(@"unit:\s*""ms""")]
    private static partial Regex Millis();

    [GeneratedRegex(@"""aw\.[^""]*_ms""")]
    private static partial Regex MillisName();

    // One line only: a CallRecord spread over lines carries the events JSONL millis, which stays ms.
    [GeneratedRegex(@"(SetTag|\.Record|\.Add)\([^;\n]*TotalMilliseconds")]
    private static partial Regex MillisRecorded();

    [Fact]
    public void Every_double_instrument_is_in_seconds()
    {
        var instruments = Projects.SelectMany(SourceTree.CSharpFiles)
            .SelectMany(f => DoubleInstrument().Matches(File.ReadAllText(f)).Select(m => (File: Path.GetFileName(f), Args: m.Groups["args"].Value)))
            .ToArray();

        instruments.ShouldNotBeEmpty();
        instruments.Where(i => !i.Args.Contains("unit: \"s\"", StringComparison.Ordinal)).Select(i => $"{i.File}: {i.Args[..Math.Min(80, i.Args.Length)]}").ShouldBeEmpty();
    }

    [Fact]
    public void No_instrument_is_in_milliseconds() =>
        Projects.SelectMany(SourceTree.CSharpFiles).Where(f => Millis().IsMatch(File.ReadAllText(f))).Select(Path.GetFileName).ShouldBeEmpty();

    [Fact]
    public void No_telemetry_name_is_suffixed_ms() =>
        Projects.SelectMany(SourceTree.CSharpFiles).Where(f => MillisName().IsMatch(File.ReadAllText(f))).Select(Path.GetFileName).ShouldBeEmpty();

    [Fact]
    public void No_metric_or_span_attribute_records_milliseconds() =>
        Projects.SelectMany(SourceTree.CSharpFiles).Where(f => MillisRecorded().IsMatch(File.ReadAllText(f))).Select(Path.GetFileName).ShouldBeEmpty();
}
