using Shouldly;
namespace AgentWorkflow.Core.Tests;

// A value that took one branch of an anyOf/oneOf is not reported for the branches it did not take; a value that fits none is one line.
public class OutputBranchProblemsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Buf : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }

    private static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static List<object?> L(params object?[] xs) => [.. xs];

    private static readonly ICommandRegistry Registry = CommandRegistry.Build([new BuiltIns(), new OutputCommands()]).Value!;

    private static Dictionary<string, object?> Type(string name) => Dict(("type", name));

    private static Dictionary<string, object?> AnyOf(params object?[] branches) => Dict(("anyOf", L(branches)));

    private static Dictionary<string, object?> OneOf(params object?[] branches) => Dict(("oneOf", L(branches)));

    private static readonly Dictionary<string, object?> CriterionObject =
        Dict(("type", "object"), ("required", L("text")), ("properties", Dict(("id", Type("string")), ("text", Type("string")))));

    // Fixture S: use-cases is a string; criteria is an array whose entries are a string or an object {id?, text}.
    internal static readonly Dictionary<string, object?> StorySchema = Dict(
        ("type", "object"),
        ("properties", Dict(
            ("title", Type("string")),
            ("use-cases", Type("string")),
            ("criteria", Dict(("type", "array"), ("items", OneOf(Type("string"), CriterionObject)))))));

    private static async Task<IReadOnlyList<string>> Problems(string command, object? output, object? schema)
    {
        var item = new ItemSnapshot("us-1", "in-progress", Dict(), 0);
        var r = await Registry.Invoke(command, new CommandContext(item, "dev", Dict(("output", output), ("schema", schema)), new Buf()), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return r.Value!.Value is IReadOnlyList<string> list ? list : (r.Value.Why is null ? [] : [r.Value.Why]);
    }

    private static Task<IReadOnlyList<string>> Check(object? output, object? schema = null) => Problems("output-violations", output, schema ?? StorySchema);

    private static Dictionary<string, object?> Story(object? useCases, object? criteria, object? title = null) =>
        Dict(("use-cases", useCases), ("criteria", criteria), ("title", title ?? "t"));

    [Fact]
    public async Task TC6_string_criteria_do_not_hide_a_wrong_use_cases()
    {
        var problems = await Check(Story(L("a"), L("x", "y", "z")));

        problems.ShouldBe(["$.use-cases: Expected type(s): 'String' but actual is 'Array'"]);
    }

    [Fact]
    public async Task TC7_object_criteria_do_not_hide_a_wrong_use_cases()
    {
        var problems = await Check(Story(L("a"), L(Dict(("text", "x")), Dict(("id", "AC2"), ("text", "y")))));

        problems.ShouldBe(["$.use-cases: Expected type(s): 'String' but actual is 'Array'"]);
    }

    [Fact]
    public async Task TC8_mixed_criteria_do_not_hide_a_wrong_use_cases()
    {
        var problems = await Check(Story(L("a"), L(Dict(("text", "x")), "y", Dict(("text", "z")))));

        problems.ShouldBe(["$.use-cases: Expected type(s): 'String' but actual is 'Array'"]);
    }

    [Fact]
    public async Task TC9_an_entry_fitting_no_shape_is_one_line_listing_each_shape_once()
    {
        var problems = await Check(Story("u", L("ok", 5, "a | b; c")));

        problems.ShouldBe(["$.criteria[1]: fits none of its accepted shapes: Expected type(s): 'String' but actual is 'Number' | Expected type(s): 'Object' but actual is 'Number'"]);
    }

    [Fact]
    public async Task TC10_boundary_entries_are_one_line_each()
    {
        const string head = "$.criteria[0]: fits none of its accepted shapes: Expected type(s): 'String' but actual is ";
        var cases = new (object? Entry, string Expected)[]
        {
            (null, head + "'Null' | Expected type(s): 'Object' but actual is 'Null'"),
            (true, head + "'True' | Expected type(s): 'Object' but actual is 'True'"),
            (L(), head + "'Array' | Expected type(s): 'Object' but actual is 'Array'"),
            (Dict(), head + "'Object' | Instance does not contain required property 'text'"),
            (Dict(("text", 5L)), head + "'Object' | text: Expected type(s): 'String' but actual is 'Number'"),
        };

        foreach (var (entry, expected) in cases)
            (await Check(Story("u", L(entry)))).ShouldBe([expected]);
    }

    [Fact]
    public async Task TC11_a_wrong_use_cases_is_named_whichever_shape_the_criteria_take()
    {
        var asStrings = await Check(Story(5L, L("x", "y")));
        var asObjects = await Check(Story(5L, L(Dict(("text", "x")), Dict(("text", "y")))));

        asStrings.ShouldBe(["$.use-cases: Expected type(s): 'String' but actual is 'Number'"]);
        asObjects.ShouldBe(asStrings);
    }

    [Fact]
    public async Task TC12_the_cap_of_three_lists_the_real_problem_not_branch_noise()
    {
        var criteria = L("a", Dict(("text", "b")), "c", Dict(("id", "AC4"), ("text", "d")), "e");
        var refused = await Problems("output-valid", Story(L("a"), criteria), StorySchema);

        refused.ShouldBe(["$.use-cases: Expected type(s): 'String' but actual is 'Array'"]);
    }

    [Fact]
    public async Task TC13_two_wrong_fields_are_both_named_and_no_criteria_path_appears()
    {
        var criteria = L("a", Dict(("text", "b")), "c", Dict(("id", "AC4"), ("text", "d")));
        var refused = await Problems("output-valid", Story(5L, criteria, 7L), StorySchema);

        refused.ShouldBe(["$.use-cases: Expected type(s): 'String' but actual is 'Number'; $.title: Expected type(s): 'String' but actual is 'Number'"]);
    }

    [Fact]
    public async Task TC16_a_metaschema_anyOf_refusal_is_one_line()
    {
        var item = new ItemSnapshot("us-1", "in-progress", Dict(), 0);
        var r = await Registry.Invoke("output-violations", new CommandContext(item, "dev", Dict(("output", Dict()), ("schema", Dict(("type", 5L)))), new Buf()), Ct);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldBe("$.type: fits none of its accepted shapes: Instance '5' is not found in allowed values | Expected type(s): 'Array' but actual is 'Number'");
    }

    [Fact]
    public async Task TC24_valid_values_are_never_refused()
    {
        var fifty = Enumerable.Range(0, 50).Select(i => i % 2 == 0 ? (object?)"x" : Dict(("text", "y"))).ToList();
        var nested = OneOf(Type("string"), Dict(("type", "object"), ("properties", Dict(("a", AnyOf(Type("string"), Type("array")))))));

        foreach (var criteria in new List<object?> { L(), L("only"), L(Dict(("text", "x"))), fifty })
            (await Check(Story("u", criteria))).ShouldBeEmpty();
        (await Check("x", AnyOf(Type("string"), Type("object")))).ShouldBeEmpty();
        (await Check("s", nested)).ShouldBeEmpty();
        (await Check(Dict(("a", "x")), nested)).ShouldBeEmpty();
    }

    [Fact]
    public async Task TC26_the_same_failing_combinator_in_two_properties_is_two_stable_lines()
    {
        var shared = AnyOf(Type("string"), Type("object"));
        var schema = Dict(("properties", Dict(("a", shared), ("b", shared))));
        var value = Dict(("a", 5L), ("b", 5L));

        var first = await Check(value, schema);
        var second = await Check(value, schema);

        first.ShouldBe(
        [
            "$.a: fits none of its accepted shapes: Expected type(s): 'String' but actual is 'Number' | Expected type(s): 'Object' but actual is 'Number'",
            "$.b: fits none of its accepted shapes: Expected type(s): 'String' but actual is 'Number' | Expected type(s): 'Object' but actual is 'Number'",
        ]);
        second.ShouldBe(first);
    }

    [Fact]
    public async Task TC27_a_passed_inner_combinator_inside_a_failed_one_names_only_the_real_fault_in_any_keyword_order()
    {
        var inner = AnyOf(Type("string"), Type("array"));
        var propsFirst = Dict(("type", "object"), ("properties", Dict(("a", inner))), ("required", L("a", "b")));
        var requiredFirst = Dict(("type", "object"), ("required", L("a", "b")), ("properties", Dict(("a", inner))));
        var value = Dict(("a", "x"));

        var first = await Check(value, OneOf(Type("string"), propsFirst));
        var second = await Check(value, OneOf(Type("string"), requiredFirst));

        first.ShouldBe(["$: fits none of its accepted shapes: Expected type(s): 'String' but actual is 'Object' | Instance does not contain required property 'b'"]);
        second.ShouldBe(first);
    }
}
