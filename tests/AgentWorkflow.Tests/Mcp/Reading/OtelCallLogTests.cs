using System.Diagnostics.Metrics;
using AgentWorkflow.Application.Telemetry;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

// Refused calls counted by violation code; tool calls carry the workflow. PROJ-198: every instrument carries the core tags.
public sealed class OtelCallLogTests
{
    private sealed record Point(string Name, long Value, Dictionary<string, object?> Tags);

    // Meters are static and tests run in parallel: each test uses its own unique tool name and reads only its own points.
    private static List<Point> Capture(Action act, string tool)
    {
        var points = new List<Point>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) =>
        {
            if (i.Meter.Name == OtelTransitionLog.MeterName && i.Name is "aw.violations" or "aw.tool_calls")
            {
                l.EnableMeasurementEvents(i);
            }
        };
        listener.SetMeasurementEventCallback<long>((i, v, tags, _) =>
        {
            var d = new Dictionary<string, object?>();
            foreach (var t in tags)
            {
                d[t.Key] = t.Value;
            }

            if (d.TryGetValue("tool", out var t2) && (string?)t2 == tool)
            {
                lock (points)
                {
                    points.Add(new(i.Name, v, d));
                }
            }
        });
        listener.Start();
        act();
        return points;
    }

    private static CallRecord Call(string tool, bool isError, string workflow = "default", IReadOnlyList<string>? codes = null) =>
        new(DateTimeOffset.UtcNow, tool, workflow, "dev", "actor-1", "AW-1", isError, 5, 10, 20, 0, ViolationCodes: codes, ItemType: "story", State: "doing", Host: "mcp");

    private static void Log(CallRecord r) => new OtelCallLog(NullLogger<OtelCallLog>.Instance).Record(r);

    [Fact]
    public void Each_violation_code_is_counted_with_the_core_tags_and_the_code()
    {
        var points = Capture(() => Log(Call("tc30", true, codes: ["not-found", "precondition-failed"])), "tc30");

        var violations = points.Where(p => p.Name == "aw.violations").ToList();
        violations.Select(p => p.Value).ShouldBe([1L, 1L]);
        violations.Select(p => string.Join(",", p.Tags.OrderBy(t => t.Key).Select(t => $"{t.Key}={t.Value}")))
            .ShouldBe(
            [
                "actor=actor-1,code=not-found,host=mcp,item=AW-1,outcome=refused,role=dev,state=doing,tool=tc30,type=story,workflow=default",
                "actor=actor-1,code=precondition-failed,host=mcp,item=AW-1,outcome=refused,role=dev,state=doing,tool=tc30,type=story,workflow=default",
            ]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Tool_calls_carry_the_outcome_and_workflow(bool isError)
    {
        var points = Capture(() => Log(Call("tc31" + isError, isError, "flow-a")), "tc31" + isError);

        var call = points.Single(p => p.Name == "aw.tool_calls");
        call.Tags["workflow"].ShouldBe("flow-a");
        call.Tags["outcome"].ShouldBe(isError ? "refused" : "ok");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_call_without_codes_records_no_violation(bool isError)
    {
        var tool = "tc32" + isError;
        var points = Capture(() => Log(Call(tool, isError)), tool);

        points.ShouldHaveSingleItem().Name.ShouldBe("aw.tool_calls");
    }

    [Fact]
    public void An_unresolvable_workflow_uses_the_placeholder()
    {
        var points = Capture(() => Log(Call("tc34", true, workflow: "", codes: ["x"])), "tc34");

        points.Select(p => p.Tags["workflow"]).ShouldBe(["unknown", "unknown"], ignoreOrder: true);
    }

    [Fact]
    public void Hostile_codes_and_workflows_collapse_to_bounded_labels()
    {
        var points = Capture(() => Log(Call("tc35", true, workflow: new string('w', 500), codes: [new string('a', 500), "bad code\n{x}"])), "tc35");

        points.Where(p => p.Name == "aw.violations").Select(p => p.Tags["code"]).ShouldBe(["other", "other"]);
        points.Select(p => p.Tags["workflow"]).Distinct().ShouldBe(["unknown"]);
    }
}
