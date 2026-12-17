using System.Text.Json;
using AgentWorkflow.Application.Telemetry;
using Shouldly;

namespace AgentWorkflow.Tests.Telemetry;

// The new fields are written, and a line written before they existed still reads.
public sealed class JsonlTransitionLogTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 10, 20, 8, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "awf-translog-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public void The_new_fields_are_written_and_round_trip()
    {
        var sent = new TransitionEvent(Now, "op-1", "J1", "go", "work", "review", "dev", "dev-1", "wf", "job", "advance", Now.AddMinutes(-5), Now.AddHours(-1), true, true);

        new JsonlTransitionLog(_folder).Record(sent);

        var line = File.ReadAllLines(Path.Combine(_folder, "2026-10-20.jsonl")).ShouldHaveSingleItem();
        JsonSerializer.Deserialize<TransitionEvent>(line, JsonlCallLog.Json).ShouldBe(sent);
    }

    [Fact]
    public void A_line_without_the_new_fields_reads_with_defaults()
    {
        const string old = """{"At":"2026-10-17T12:00:00+00:00","Operation":"op-1","Item":"J1","Trigger":"go","From":"a","To":"b","Role":"dev","Actor":"dev-1"}""";

        var read = JsonSerializer.Deserialize<TransitionEvent>(old, JsonlCallLog.Json).ShouldNotBeNull();

        (read.Workflow, read.Type, read.Source, read.EnteredFrom, read.Started, read.Rework, read.Terminal).ShouldBe(("", "", "submit", null, null, false, false));
    }
}
