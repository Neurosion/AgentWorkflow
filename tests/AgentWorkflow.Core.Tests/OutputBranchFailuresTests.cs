using Shouldly;
namespace AgentWorkflow.Core.Tests;

// OutputSchema.Failures feeds `holds:` constraints, gates and output reviews with the library's failures keyword by keyword.
// Errors of a branch the value did not take are dropped; a failed combinator keeps its own failure and its branches, uncollapsed.
public class OutputBranchFailuresTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private const string Yaml = """
        roles: [dev]
        parts: { size: {type: string} }
        types:
          task:
            initial: open
            holds: [{schema: {properties: {size: {type: string}}}}]
            states:
              open: {}
        """;

    // The evaluator the loader wires into every `holds:` consumer: OutputSchema.Failures.
    private static SchemaEvaluator Failures()
    {
        var loader = new ProductYamlLoader(new ICommandSource[] { new LogCommands(), new PartCommands(), new OutputCommands(), new GateCommands() });
        var loaded = loader.LoadCombined(Yaml);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        return loaded.Value!.Constraints!.Evaluate!;
    }

    private static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static List<object?> L(params object?[] xs) => [.. xs];

    private static Dictionary<string, object?> Story(object? useCases, object? criteria) => Dict(("use-cases", useCases), ("criteria", criteria));

    private static string[] Summary(IEnumerable<SchemaFailure> failures) => [.. failures.Select(f => $"{f.Keyword}|{f.KeywordLocation}|{f.Path}")];

    [Fact]
    public void TC17_a_passed_combinator_leaves_no_failure_for_its_untaken_branch()
    {
        var failures = Failures()(Story(L("a"), L("x", Dict(("text", "y")))), OutputBranchProblemsTests.StorySchema);

        Summary(failures).ShouldBe(["type|/properties/use-cases/type|/use-cases"]);
    }

    [Fact]
    public void TC18_a_failed_combinator_keeps_the_librarys_own_failure_and_its_branches()
    {
        var failures = Failures()(Story("u", L(5L)), OutputBranchProblemsTests.StorySchema);

        Summary(failures).ShouldBe(
        [
            "oneOf|/properties/criteria/items/oneOf|/criteria/0",
            "type|/properties/criteria/items/oneOf/0/type|/criteria/0",
            "type|/properties/criteria/items/oneOf/1/type|/criteria/0",
        ]);
        failures.ShouldNotContain(f => f.Message.Contains("fits none of its accepted shapes", StringComparison.Ordinal));
    }

    [Fact]
    public void TC19_a_oneOf_with_two_matches_keeps_the_librarys_failure()
    {
        var schema = Dict(("oneOf", L(Dict(("type", "string")), Dict(("type", "string"), ("minLength", 1L)))));

        var failures = Failures()("x", schema);

        Summary(failures).ShouldBe(["oneOf|/oneOf|"]);
    }

    [Fact]
    public async Task TC20_a_holds_constraint_names_the_part_that_is_wrong_not_a_criterion_branch()
    {
        var parts = Dict(("use-cases", Dict(("title", "Use Cases"))), ("criteria", Dict(("title", "Criteria"))));
        // criteria first, so a leaked branch failure would be the first one the constraint reads
        var props = (Dictionary<string, object?>)OutputBranchProblemsTests.StorySchema["properties"]!;
        var schema = Dict(("properties", Dict(("criteria", props["criteria"]), ("use-cases", props["use-cases"]))));
        var arg = Dict(("schema", schema), ("parts", parts));
        var constraint = Constraints.Make("use-cases", Predicates.Holds, arg, null, null, null);
        var item = new ItemSnapshot("i", "s", Story(L("a"), L("x", Dict(("text", "y")))), 0);

        var violation = await Constraints.Check(constraint, item, null, Ct, Failures());

        violation.ShouldNotBeNull();
        violation.Message.ShouldContain("Use Cases");
        violation.Message.ShouldNotContain("Criteria");
    }

    [Fact]
    public void TC21_a_passed_inner_combinator_inside_a_failed_one_leaves_no_failure_for_its_field()
    {
        var inner = Dict(("anyOf", L(Dict(("type", "string")), Dict(("type", "array")))));
        var objectBranch = Dict(("type", "object"), ("properties", Dict(("a", inner))), ("required", L("a", "b")));
        var schema = Dict(("oneOf", L(Dict(("type", "string")), objectBranch)));

        var failures = Failures()(Dict(("a", "x")), schema);

        failures.ShouldNotContain(f => f.Path == "/a");
        failures.ShouldContain(f => f.Keyword == "required");
    }
}
