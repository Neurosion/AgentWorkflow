using Shouldly;
namespace AgentWorkflow.Core.Tests;

// samples/agentworkflow.workflow.yaml, story `backlog` -> `drafted`: the refusal of the business-analyst output names the fields that are wrong and no entry that is fine.
public sealed class OutputBranchRefusalTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Prefix = "No condition passed for 'submit' in state 'backlog'. Condition 'output-valid' is not met: ";

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static List<object?> L(params object?[] xs) => [.. xs];

    private static async Task<(Outcome<FireResult> Result, InMemoryStateStore Store)> Draft(object? useCases, object? criteria)
    {
        var def = ProductSamplesTests.Load("agentworkflow.workflow.yaml").Value!;
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("S-1", "backlog", D((HierarchyFields.Type, "story"), ("title", "T"), (LeaseFields.ClaimedBy, "ba-1"), (LeaseFields.Expires, "2099-01-01T00:00:00Z")), 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FixedClock()));
        var output = D(("description", "d"), ("use-cases", useCases), ("criteria", criteria));
        var result = await engine.Fire(new Event("submit", "S-1", "business-analyst", D(("trigger", "drafted"), ("actor", "ba-1"), ("output", output))), Ct);
        return (result, store);
    }

    private static string[] Problems(Outcome<FireResult> refused)
    {
        refused.IsOk.ShouldBeFalse();
        refused.Violation!.Code.ShouldBe("schema-invalid");
        refused.Violation.Message.ShouldStartWith(Prefix);
        return refused.Violation.Message[Prefix.Length..].TrimEnd('.').Split("; ");
    }

    private static readonly Dictionary<string, object?> Obj = D(("text", "x"));

    [Fact]
    public async Task TC21_a_wrong_use_cases_is_the_only_problem_whatever_shape_the_criteria_take()
    {
        foreach (var criteria in new List<object?> { L("x", "y", "z"), L(Obj, D(("text", "y"))), L(Obj, "y", Obj) })
        {
            var (result, _) = await Draft(L("a"), criteria);

            Problems(result).ShouldBe(["$.use-cases: Expected type(s): 'String' but actual is 'Array'"]);
        }
    }

    [Fact]
    public async Task TC22_a_criterion_fitting_no_shape_is_one_line_per_entry()
    {
        var (one, _) = await Draft("u", L("ok", 5L));
        var (two, _) = await Draft("u", L(5L, true));

        Problems(one).ShouldBe(["$.criteria[1]: fits none of its accepted shapes: Expected type(s): 'String' but actual is 'Number' | Expected type(s): 'Object' but actual is 'Number'"]);
        Problems(two).ShouldBe(
        [
            "$.criteria[0]: fits none of its accepted shapes: Expected type(s): 'String' but actual is 'Number' | Expected type(s): 'Object' but actual is 'Number'",
            "$.criteria[1]: fits none of its accepted shapes: Expected type(s): 'String' but actual is 'True' | Expected type(s): 'Object' but actual is 'True'",
        ]);
    }

    [Fact]
    public async Task TC23_valid_criteria_are_accepted_in_every_shape()
    {
        foreach (var criteria in new List<object?> { L("x", "y"), L(Obj, D(("text", "y"))), L("x", Obj) })
        {
            var (result, store) = await Draft("u", criteria);

            result.IsOk.ShouldBeTrue($"{result.Violation?.Code}: {result.Violation?.Message}");
            (await store.Get("S-1", Ct))!.State.ShouldNotBe("backlog");
        }
    }
}
