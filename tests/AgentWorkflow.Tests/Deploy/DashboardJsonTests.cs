using System.Diagnostics.Metrics;
using System.Text.RegularExpressions;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Cli.Agents.Run;
using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Mcp.Composition;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Deploy;

public sealed partial class DashboardJsonTests
{
    private static readonly string[] Rows = ["Throughput", "Tokens", "Workflow health"];

    [Fact]
    public void Dashboard_has_its_uid_and_the_three_rows()
    {
        using var doc = DashboardFile.Load();

        doc.RootElement.GetProperty("uid").GetString().ShouldBe("agentworkflow");
        DashboardFile.Panels(doc).Where(p => p.GetProperty("type").GetString() == "row").Select(DashboardFile.Title)
            .ShouldBe(Rows);
    }

    [Fact]
    public void Variables_are_multi_with_all_matching_everything()
    {
        using var doc = DashboardFile.Load();

        var list = doc.RootElement.GetProperty("templating").GetProperty("list").EnumerateArray().ToList();
        list.Select(v => v.GetProperty("name").GetString()).ShouldBe([.. DashboardFile.Variables, "groupby", .. DashboardFile.Weights]);
        list.Take(DashboardFile.Variables.Length).ShouldAllBe(v => v.GetProperty("multi").GetBoolean() && v.GetProperty("includeAll").GetBoolean()
            && v.GetProperty("allValue").GetString() == ".*");
    }

    // No panel carries its own period; every window comes from the time picker.
    [Fact]
    public void No_period_is_hard_coded()
    {
        using var doc = DashboardFile.Load();

        foreach (var key in new[] { "timeFrom", "timeShift", "hideTimeOverride", "interval", "maxDataPoints" })
        {
            DashboardFile.NonRowPanels(doc).Where(p => p.TryGetProperty(key, out _)).Select(DashboardFile.Title).ShouldBeEmpty(key);
        }

        foreach (var panel in DashboardFile.NonRowPanels(doc))
        {
            foreach (var expr in DashboardFile.Exprs(panel))
            {
                WindowPattern().Matches(expr).Select(m => m.Groups[1].Value).Distinct()
                    .ShouldBeSubsetOf(["$__range", "$__interval"], DashboardFile.Title(panel));
                OffsetPattern().Matches(expr).Select(m => m.Groups[1].Value).Distinct()
                    .ShouldBeSubsetOf(["$__range", "$__interval"], DashboardFile.Title(panel));
                expr.ShouldNotContain("increase(");
                expr.ShouldNotContain("rate(");
            }
        }
    }

    // Counter and histogram reads use delta form D; gauge reads go through the newest-snapshot selector N.
    [Fact]
    public void Counters_use_delta_form_and_gauges_use_the_newest_snapshot()
    {
        using var doc = DashboardFile.Load();
        var gauges = new[] { "aw_items_wip", "aw_item_last_transition_seconds" };

        foreach (var panel in DashboardFile.NonRowPanels(doc))
        {
            foreach (var expr in DashboardFile.Exprs(panel))
            {
                var metrics = DashboardFile.Selectors(expr).Select(s => s.Metric).Distinct().ToList();
                if (metrics.Intersect(gauges).Any())
                {
                    expr.Contains("and on (service_instance_id)").ShouldBeTrue(DashboardFile.Title(panel));
                    expr.Contains("group_left () max by (aw_workspace) (aw_snapshot_time_seconds)").ShouldBeTrue(DashboardFile.Title(panel));
                }

                var counters = DashboardFile.Selectors(expr)
                    .Where(x => x.Metric.EndsWith("_total") || x.Metric.EndsWith("_bucket") || x.Metric.EndsWith("_count"))
                    .Select(x => $"{x.Metric}{{{x.Matchers}}}")
                    .Distinct();
                foreach (var selector in counters)
                {
                    var deltas = new[] { "$__range", "$__interval" }.Sum(w => Occurrences(expr,
                        $"(((max_over_time({selector}[{w}]) - {selector} offset {w}) >= 0) or max_over_time({selector}[{w}]))"));
                    deltas.ShouldBeGreaterThan(0, $"{DashboardFile.Title(panel)}: {selector} not in delta form");
                    Occurrences(expr, selector).ShouldBe(deltas * 3, $"{DashboardFile.Title(panel)}: {selector} read outside delta form");
                }
            }
        }
    }

    private static int Occurrences(string text, string part) => (text.Length - text.Replace(part, "").Length) / part.Length;

    [Fact]
    public void Every_selector_carries_the_matchers_of_its_family()
    {
        using var doc = DashboardFile.Load();

        foreach (var panel in DashboardFile.NonRowPanels(doc))
        {
            foreach (var expr in DashboardFile.Exprs(panel))
            {
                foreach (var (metric, matchers) in DashboardFile.Selectors(expr))
                {
                    matchers.Contains("aw_workspace=~\"$workspace\"").ShouldBeTrue(metric);
                    if (metric.StartsWith("claude_code_"))
                    {
                        matchers.Contains("aw_role=~\"$role\"").ShouldBeTrue(metric);
                        matchers.Contains("aw_item=~\"$item\"").ShouldBeTrue(metric);
                        matchers.Contains("model=~\"$model\"").ShouldBeTrue(metric);
                    }
                    else
                    {
                        matchers.Contains("model=").ShouldBeFalse(metric);
                        if (metric != "aw_snapshot_time_seconds")
                        {
                            matchers.Contains("workflow=~\"$workflow\"").ShouldBeTrue(metric);
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public void Per_item_panels_exist_for_item_scoped_series_only()
    {
        using var doc = DashboardFile.Load();

        var perItem = DashboardFile.NonRowPanels(doc)
            .Where(p => DashboardFile.Exprs(p).Any(e => e.Contains("by (item") || e.Contains("by (aw_item")))
            .Select(DashboardFile.Title)
            .ToList();

        perItem.ShouldBe([
            "Tokens per work item and role: workflow vs Claude",
            "End-to-end duration per item",
        ]);
    }

    [Fact]
    public void Drift_panel_counts_the_claude_types_the_run_side_counts()
    {
        using var doc = DashboardFile.Load();

        var drift = DashboardFile.NonRowPanels(doc).Single(p => DashboardFile.Title(p).StartsWith("Tokens per work item"));

        DashboardFile.Exprs(drift)[1].ShouldContain($"type=~\"{string.Join('|', RunTokenBasis.ClaudeTypes)}\"");
        DashboardFile.Exprs(drift)[0].ShouldContain("aw_run_tokens_total");
        DashboardFile.Exprs(drift)[0].ShouldContain("item!=\"none\"");
    }

    [Fact]
    public void Dashboard_has_no_usd_and_weights_are_textboxes_defaulting_to_one()
    {
        using var doc = DashboardFile.Load();

        File.ReadAllText(DashboardFile.Path).ShouldNotContain("USD");
        var weights = doc.RootElement.GetProperty("templating").GetProperty("list").EnumerateArray()
            .Where(v => v.GetProperty("type").GetString() == "textbox").ToList();
        weights.Select(v => v.GetProperty("name").GetString()).ShouldBe(DashboardFile.Weights);
        weights.ShouldAllBe(v => v.GetProperty("query").GetString() == "1");
    }

    // Every Claude token read weights all four types, except the raw drift columns, cache-share and cache-creation panels, which show raw tokens.
    [Fact]
    public void Token_panels_weight_every_type_except_drift()
    {
        using var doc = DashboardFile.Load();

        foreach (var panel in DashboardFile.NonRowPanels(doc))
        {
            foreach (var expr in DashboardFile.Exprs(panel).Where(e => e.Contains("claude_code_token_usage_tokens_total")))
            {
                if ((DashboardFile.Title(panel).StartsWith("Tokens per work item") && expr.Contains("type=~\"")) || DashboardFile.Title(panel).StartsWith("Cache share") || DashboardFile.Title(panel).StartsWith("Cache creation"))
                {
                    expr.Contains("$w_").ShouldBeFalse(DashboardFile.Title(panel));
                    continue;
                }

                foreach (var weight in DashboardFile.Weights)
                {
                    expr.Contains($"*${weight}").ShouldBeTrue($"{DashboardFile.Title(panel)}: {weight}");
                }
            }
        }
    }

    [Fact]
    public void Distribution_panels_are_heatmaps_and_transition_mix_is_a_pie()
    {
        using var doc = DashboardFile.Load();
        var panels = DashboardFile.NonRowPanels(doc);

        foreach (var (title, metric) in new[] { ("Cycle time distribution", "aw_cycle_time_seconds_bucket") })
        {
            var p = panels.Single(x => DashboardFile.Title(x) == title);
            p.GetProperty("type").GetString().ShouldBe("heatmap");
            DashboardFile.Exprs(p).Single().ShouldContain(metric);
            DashboardFile.Exprs(p).Single().ShouldStartWith("sum by (le)");
        }

        var hist = panels.Single(x => DashboardFile.Title(x) == "Stage duration distribution, selected range");
        hist.GetProperty("type").GetString().ShouldBe("barchart");
        DashboardFile.Exprs(hist).Single().ShouldContain("aw_stage_duration_seconds_bucket");

        var pie = panels.Single(x => DashboardFile.Title(x) == "Transitions by target state, selected range");
        pie.GetProperty("type").GetString().ShouldBe("piechart");
        pie.GetProperty("targets")[0].GetProperty("instant").GetBoolean().ShouldBeTrue();
        panels.Select(DashboardFile.Title).ShouldNotContain("Items finished, selected range");
        panels.Select(DashboardFile.Title).ShouldNotContain("Transitions, selected range");
    }

    [Fact]
    public void Tool_error_rate_has_an_overall_stat_and_a_per_tool_bar_gauge()
    {
        using var doc = DashboardFile.Load();
        var panels = DashboardFile.NonRowPanels(doc);

        panels.Single(p => DashboardFile.Title(p) == "Tool error rate").GetProperty("type").GetString().ShouldBe("stat");
        var bars = panels.Single(p => DashboardFile.Title(p) == "Tool error rate by tool");
        bars.GetProperty("type").GetString().ShouldBe("bargauge");
        var target = bars.GetProperty("targets")[0];
        target.GetProperty("instant").GetBoolean().ShouldBeTrue();
        target.GetProperty("legendFormat").GetString().ShouldBe("{{tool}}");
        var expr = DashboardFile.Exprs(bars).Single();
        expr.ShouldContain("sum by (tool)");
        expr.ShouldContain("topk(20");
        expr.ShouldContain("outcome=\"refused\"");
    }

    // Claude Code emits its own series; only the labels the launch adds to them are ours to check.
    private const string ClaudePrefix = "claude_code_";

    [Fact]
    public async Task Every_workflow_metric_queried_is_one_the_product_emits()
    {
        using var doc = DashboardFile.Load();
        var emitted = await EmittedSeries.Collect();

        var queried = DashboardFile.NonRowPanels(doc).SelectMany(DashboardFile.Exprs).SelectMany(DashboardFile.Metrics)
            .Concat(DashboardFile.VariableQueries(doc).Select(q => q.Metric))
            .Where(m => !m.StartsWith(ClaudePrefix))
            .Distinct();

        queried.Except(emitted.Keys).ShouldBeEmpty();
    }

    [Fact]
    public async Task Every_label_filtered_or_grouped_on_is_one_the_metric_carries()
    {
        using var doc = DashboardFile.Load();
        var emitted = await EmittedSeries.Collect();
        var launched = EmittedSeries.LaunchLabels;
        var unknown = new List<string>();
        foreach (var panel in DashboardFile.NonRowPanels(doc))
        {
            foreach (var expr in DashboardFile.Exprs(panel))
            {
                foreach (var (metric, matchers) in DashboardFile.Selectors(expr))
                {
                    var missing = DashboardFile.MatcherLabels(matchers)
                        .Where(l => metric.StartsWith(ClaudePrefix) ? l.StartsWith("aw_") && !launched.Contains(l) : !emitted[metric].Contains(l));
                    unknown.AddRange(missing.Select(l => $"{DashboardFile.Title(panel)}: {metric}{{{l}}}"));
                }

                // "key" is made by the expression itself; $groupby offers Claude's own labels.
                var carried = DashboardFile.Metrics(expr)
                    .SelectMany(m => m.StartsWith(ClaudePrefix) ? launched : emitted[m])
                    .Append("key").Append("${groupby:csv}").ToHashSet();
                unknown.AddRange(DashboardFile.GroupingLabels(expr).Where(l => !carried.Contains(l)).Select(l => $"{DashboardFile.Title(panel)}: by {l}"));
            }
        }

        unknown.AddRange(DashboardFile.VariableQueries(doc)
            .Where(q => !q.Metric.StartsWith(ClaudePrefix) && !emitted[q.Metric].Contains(q.Label))
            .Select(q => $"variable: {q.Metric} {q.Label}"));

        unknown.Distinct().ShouldBeEmpty();
    }

    [Fact]
    public void Every_panel_shows_text_when_it_has_no_data()
    {
        using var doc = DashboardFile.Load();

        DashboardFile.NonRowPanels(doc).Where(p => !p.GetProperty("fieldConfig").GetProperty("defaults").TryGetProperty("noValue", out _))
            .Select(DashboardFile.Title).ShouldBeEmpty();
    }

    // The series the product's emitters produce, under the names and labels the collector's Prometheus exporter gives them.
    private static class EmittedSeries
    {
        private static readonly string[] ResourceLabels = [Label(TelemetryNames.WorkspaceAttribute), "service_instance_id"];

        public static IReadOnlySet<string> LaunchLabels { get; } = new[]
        {
            TelemetryNames.WorkspaceAttribute, TelemetryNames.Attributes.Role, TelemetryNames.Attributes.Item,
            TelemetryNames.Attributes.Type, TelemetryNames.Attributes.State, TelemetryNames.Attributes.Actor,
        }.Select(Label).ToHashSet();

        public static async Task<IReadOnlyDictionary<string, HashSet<string>>> Collect()
        {
            var series = new Dictionary<string, HashSet<string>>();
            // The meter is process-wide: only measurements of this workflow id, or of the gauges built here, count.
            var workflow = "dash-" + Guid.NewGuid().ToString("N");
            using var gaugeMeter = new Meter(TelemetryNames.MeterName);
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Meter.Name == TelemetryNames.MeterName)
                    {
                        l.EnableMeasurementEvents(instrument);
                    }
                },
            };
            void Add(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
            {
                var ours = instrument.Meter == gaugeMeter;
                foreach (var tag in tags)
                {
                    ours |= tag.Key == TelemetryNames.Tags.Workflow && workflow.Equals(tag.Value);
                }

                if (!ours)
                {
                    return;
                }

                var labels = tags.ToArray().Select(t => Label(t.Key)).Concat(ResourceLabels).ToList();
                lock (series)
                {
                    foreach (var (name, extra) in Names(instrument))
                    {
                        if (!series.TryGetValue(name, out var known))
                        {
                            series[name] = known = [];
                        }

                        known.UnionWith(labels.Concat(extra));
                    }
                }
            }

            listener.SetMeasurementEventCallback<long>((i, _, tags, _) => Add(i, tags));
            listener.SetMeasurementEventCallback<double>((i, _, tags, _) => Add(i, tags));
            listener.Start();
            await Emit(workflow, gaugeMeter);
            listener.RecordObservableInstruments();

            return series;
        }

        private static async Task Emit(string workflow, Meter gaugeMeter)
        {
            var at = DateTimeOffset.UnixEpoch.AddDays(1);
            new OtelTransitionLog(NullLogger<OtelTransitionLog>.Instance).Record(new TransitionEvent(
                at, "op", "I-1", "t", "a", "b", "r", "who", workflow, "type", TransitionSources.Expiry,
                EnteredFrom: at.AddHours(-1), Started: at.AddHours(-2), Rework: true, Terminal: true));

            var call = new CallRecord(at, "tool", workflow, "r", "who", "I-1", true, 1, 1, 1, 0, StrayIdentity: true, ViolationCodes: ["code"]);
            CoreTelemetry.Record(call);
            new McpCallMetrics().Record(call);

            var launches = new LaunchTelemetryRunLog(Substitute.For<IRunLog>(), Substitute.For<ICallLog>(), workflow);
            var exit = new AgentExit(ExitKind.Completed, Tokens: 1, Turns: 1);
            await launches.AppendAsync(new RunRecord("I-1", "r", "agent", "who", 1, at, at, Attempt.Advanced, exit), TestContext.Current.CancellationToken);

            var gauges = new OtelWorkflowGauges(gaugeMeter);
            gauges.Update(new WorkflowSnapshot(at, [new WipCount(workflow, "type", "a", 1)], [new ItemMark(workflow, "type", "a", "I-1", at, true)]));
        }

        private static IEnumerable<(string Name, string[] Labels)> Names(Instrument instrument)
        {
            var name = Label(instrument.Name);
            var unit = instrument.Unit switch { "s" => "_seconds", "By" => "_bytes", _ => "" };
            if (!name.EndsWith(unit, StringComparison.Ordinal))
            {
                name += unit;
            }

            var kind = instrument.GetType().GetGenericTypeDefinition();
            if (kind == typeof(Histogram<>))
            {
                return [(name + "_bucket", ["le"]), (name + "_sum", []), (name + "_count", [])];
            }

            return [(kind == typeof(Counter<>) ? name + "_total" : name, [])];
        }

        private static string Label(string name) => name.Replace('.', '_');
    }

    [GeneratedRegex(@"\[([^\]]*)\]")]
    private static partial Regex WindowPattern();

    [GeneratedRegex(@"offset ([^\s)]+)")]
    private static partial Regex OffsetPattern();
}
