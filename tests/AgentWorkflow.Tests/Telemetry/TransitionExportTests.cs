using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Tests.Mcp.Reading;
using AgentWorkflow.Tests.Security;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using OpenTelemetry.Metrics;
using Shouldly;

namespace AgentWorkflow.Tests.Telemetry;

// A claim and a submit on the production composition reach a metric exporter as aw.transitions.
public sealed class TransitionExportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The meter is process-wide, so unique item and actor ids keep other tests' points out.
    private readonly string _item = "EXP-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _actor = "u" + Guid.NewGuid().ToString("N")[..12];

    [Fact]
    public async Task A_claim_and_a_submit_each_export_one_transition_point()
    {
        var points = await ExportedTransitions();

        var expected = new[]
        {
            Point("claim", "open", "working"),
            Point("finish", "working", "review"),
        };
        points.Select(p => p.Tags).ShouldBe(expected, ignoreOrder: true);
        points.Select(p => p.Count).ShouldBe([1L, 1L]);
    }

    [Fact]
    public async Task Nothing_is_exported_for_the_item_when_transitions_are_not_recorded()
    {
        var points = await ExportedTransitions(s => s.AddSingleton(Substitute.For<ITransitionLog>()));

        points.ShouldBeEmpty();
    }

    private string Point(string trigger, string from, string to) => Render(new Dictionary<string, string?>
    {
        ["workflow"] = "default",
        ["type"] = "story",
        ["trigger"] = trigger,
        ["from"] = from,
        ["to"] = to,
        ["role"] = "dev",
        ["rework"] = "false",
        ["source"] = TransitionSources.Submit,
        ["item"] = _item,
        ["state"] = to,
        ["actor"] = _actor,
        ["outcome"] = "ok",
    });

    private static string Render(IEnumerable<KeyValuePair<string, string?>> tags) =>
        string.Join(',', tags.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => $"{t.Key}={t.Value}"));

    // Claims and finishes one story through the MCP tools, then returns this item's aw.transitions points.
    private async Task<IReadOnlyList<(string Tags, long Count)>> ExportedTransitions(Action<IServiceCollection>? replace = null)
    {
        var exported = new List<Metric>();
        var config = TestServer.Config();
        config["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:1";
        // No collector listens: a short export timeout keeps shutdown quick.
        config["OTEL_EXPORTER_OTLP_TIMEOUT"] = "100";
        config["Telemetry:SnapshotSeconds"] = "0";
        await using var server = await TestServer.StartAsync(
            config,
            services =>
            {
                services.ConfigureOpenTelemetryMeterProvider(b => b.AddInMemoryExporter(exported));
                replace?.Invoke(services);
            },
            TestTokens.Mint("default", "dev", _actor));
        await server.SeedAsync(_item, "open", "story");

        var claimed = await server.CallAsync("claim_next", new() { ["item"] = _item });
        claimed.IsError.ShouldNotBe(true, TestServer.Json(claimed).ToString());
        var submitted = await server.CallAsync("submit", new() { ["item"] = _item, ["trigger"] = "finish", ["output"] = new { notes = "done" } });
        submitted.IsError.ShouldNotBe(true, TestServer.Json(submitted).ToString());
        server.Services.GetRequiredService<MeterProvider>().ForceFlush();

        var result = new List<(string, long)>();
        foreach (var metric in exported.Where(m => m.Name == TelemetryNames.Core.Transitions).Distinct())
        {
            foreach (ref readonly var point in metric.GetMetricPoints())
            {
                var tags = new Dictionary<string, string?>();
                foreach (var tag in point.Tags)
                {
                    tags[tag.Key] = tag.Value?.ToString();
                }

                if (tags.GetValueOrDefault("item") == _item)
                {
                    result.Add((Render(tags), point.GetSumLong()));
                }
            }
        }

        return result;
    }
}
