using Shouldly;
namespace AgentWorkflow.Core.Tests;

public class OutputCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Buf : IWriteBuffer
    {
        public List<WriteOp> Ops { get; } = [];
        public void Add(WriteOp op) => Ops.Add(op);
    }

    private static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static readonly ICommandRegistry Registry = CommandRegistry.Build([new BuiltIns(), new OutputCommands(), new OutputWriteCommands(new SystemClock())]).Value!;

    private static readonly ItemSnapshot Running = new("us-1", "in-progress", Dict(), 0);

    private static async Task<(Outcome<CommandResult> Result, List<WriteOp> Ops)> Run(string command, params (string, object?)[] inputs)
    {
        var buf = new Buf();
        var r = await Registry.Invoke(command, new CommandContext(Running, "dev", Dict(inputs), buf), Ct);
        return (r, buf.Ops);
    }

    private static async Task<bool> Flag(string command, params (string, object?)[] inputs)
    {
        var (r, _) = await Run(command, inputs);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return (bool)r.Value!.Value!;
    }

    private static async Task<IReadOnlyList<string>> Problems(string command, params (string, object?)[] inputs)
    {
        var (r, _) = await Run(command, inputs);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return (IReadOnlyList<string>)r.Value!.Value!;
    }

    private static List<object?> L(params object?[] items) => [.. items];

    // ---- output-requires ----

    [Fact]
    public async Task Requires_AllPresent_True()
    {
        var output = Dict(("summary", "done"), ("tags", L("a")), ("score", 0L), ("flag", false));
        (await Flag("output-requires", ("output", output), ("keys", L("summary", "tags", "score", "flag")))).ShouldBeTrue();
    }

    [Fact]
    public async Task Requires_KeysAsCommaString()
    {
        var output = Dict(("a", "x"), ("b", "y"));
        (await Flag("output-requires", ("output", output), ("keys", "a, b"))).ShouldBeTrue();
        (await Flag("output-requires", ("output", output), ("keys", "a, c"))).ShouldBeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Requires_NullOrBlankString_False(string? value) =>
        (await Flag("output-requires", ("output", Dict(("a", value))), ("keys", L("a")))).ShouldBeFalse();

    [Fact]
    public async Task Requires_EmptyList_False() =>
        (await Flag("output-requires", ("output", Dict(("a", L()))), ("keys", L("a")))).ShouldBeFalse();

    [Fact]
    public async Task Requires_MissingKey_False() =>
        (await Flag("output-requires", ("output", Dict()), ("keys", L("a")))).ShouldBeFalse();

    [Fact]
    public async Task Requires_OutputNotObject_False() =>
        (await Flag("output-requires", ("output", "text"), ("keys", L("a")))).ShouldBeFalse();

    [Theory]
    [InlineData("output")]
    [InlineData("keys")]
    public async Task Requires_MissingInput_Violation(string omit)
    {
        var inputs = new[] { ("output", (object?)Dict()), ("keys", L("a")) }.Where(p => p.Item1 != omit).ToArray();
        var (r, _) = await Run("output-requires", inputs);
        r.Violation!.Code.ShouldBe("missing-input");
    }

    [Fact]
    public async Task Requires_KeysWrongShape_Violation()
    {
        var (r, _) = await Run("output-requires", ("output", Dict()), ("keys", 5L));
        r.Violation!.Code.ShouldBe("invalid-input");
    }

    // ---- schema subset ----

    private static Dictionary<string, object?> Obj(Dictionary<string, object?> props, params string[] required) =>
        Dict(("type", "object"), ("properties", props), ("required", L(required.Cast<object?>().ToArray())));

    private static async Task<bool> Valid(object? output, object? schema) => await Flag("output-valid", ("output", output), ("schema", schema));

    [Fact]
    public async Task Schema_ValidOutput_TrueAndNoViolations()
    {
        var schema = Obj(Dict(("summary", Dict(("type", "string"))), ("count", Dict(("type", "integer")))), "summary");
        var output = Dict(("summary", "ok"), ("count", 3L));
        (await Valid(output, schema)).ShouldBeTrue();
        (await Problems("output-violations", ("output", output), ("schema", schema))).ShouldBeEmpty();
    }

    [Fact]
    public async Task Schema_MissingRequired_ReportsPath()
    {
        var schema = Obj(Dict(("summary", Dict(("type", "string")))), "summary");
        (await Valid(Dict(), schema)).ShouldBeFalse();
        var p = await Problems("output-violations", ("output", Dict()), ("schema", schema));
        var only = p.ShouldHaveSingleItem();
        only.ShouldStartWith("$:");
        only.ShouldContain("'summary'");
    }

    [Fact]
    public async Task Schema_NestedRequiredAndItems_PathTracked()
    {
        var finding = Obj(Dict(("file", Dict(("type", "string"))), ("line", Dict(("type", "integer"), ("minimum", 1L)))), "file", "line");
        var schema = Obj(Dict(("findings", Dict(("type", "array"), ("items", finding)))), "findings");
        var output = Dict(("findings", L(
            Dict(("file", "a.cs"), ("line", 4L)),
            Dict(("file", "b.cs")),
            Dict(("file", 9L), ("line", 0L)))));
        var p = await Problems("output-violations", ("output", output), ("schema", schema));
        p.Count.ShouldBe(3);
        p.ShouldContain(m => m.StartsWith("$.findings[1]:", StringComparison.Ordinal) && m.Contains("'line'"));
        p.ShouldContain(m => m.StartsWith("$.findings[2].file:", StringComparison.Ordinal));
        p.ShouldContain(m => m.StartsWith("$.findings[2].line:", StringComparison.Ordinal));
        (await Valid(output, schema)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("object", true)]
    [InlineData("array", false)]
    [InlineData("string", false)]
    [InlineData("number", false)]
    [InlineData("null", false)]
    public async Task Schema_TypeObject_OnlyAcceptsObject(string type, bool expected) =>
        (await Valid(Dict(), Dict(("type", type)))).ShouldBe(expected);

    [Theory]
    [InlineData(1L, "integer", true)]
    [InlineData(1.0, "integer", true)]
    [InlineData(1.5, "integer", false)]
    [InlineData(1.5, "number", true)]
    [InlineData(2L, "number", true)]
    [InlineData("1", "number", false)]
    [InlineData(true, "boolean", true)]
    [InlineData(1L, "boolean", false)]
    [InlineData(null, "null", true)]
    [InlineData(null, "string", false)]
    [InlineData("s", "string", true)]
    public async Task Schema_ScalarTypes(object? value, string type, bool expected) =>
        (await Valid(value, Dict(("type", type)))).ShouldBe(expected);

    [Fact]
    public async Task Schema_ArrayType()
    {
        (await Valid(L(1L), Dict(("type", "array")))).ShouldBeTrue();
        (await Valid("abc", Dict(("type", "array")))).ShouldBeFalse();
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("c", false)]
    [InlineData(1L, true)]
    [InlineData(1.0, true)]
    [InlineData(2L, false)]
    public async Task Schema_Enum_NumbersCompareByValue(object? value, bool expected) =>
        (await Valid(value, Dict(("enum", L("a", "b", 1L))))).ShouldBe(expected);

    [Fact]
    public async Task Schema_EnumOfDoubleMatchesLong() =>
        (await Valid(3L, Dict(("enum", L(3.0))))).ShouldBeTrue();

    [Theory]
    [InlineData("ab", false)]
    [InlineData("abc", true)]
    [InlineData("abcde", true)]
    [InlineData("abcdef", false)]
    public async Task Schema_StringLength(string value, bool expected) =>
        (await Valid(value, Dict(("minLength", 3L), ("maxLength", 5L)))).ShouldBe(expected);

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public async Task Schema_ItemCount(int count, bool expected) =>
        (await Valid(L(Enumerable.Repeat((object?)1L, count).ToArray()), Dict(("minItems", 1L), ("maxItems", 3L)))).ShouldBe(expected);

    [Theory]
    [InlineData(0L, false)]
    [InlineData(1L, true)]
    [InlineData(2.5, true)]
    [InlineData(10L, true)]
    [InlineData(10.5, false)]
    public async Task Schema_MinMax_AcrossLongAndDouble(object value, bool expected) =>
        (await Valid(value, Dict(("minimum", 1L), ("maximum", 10.0)))).ShouldBe(expected);

    [Fact]
    public async Task Schema_AdditionalPropertiesFalse_RejectsExtra()
    {
        var schema = Dict(("properties", Dict(("a", Dict()))), ("additionalProperties", false));
        (await Valid(Dict(("a", 1L)), schema)).ShouldBeTrue();
        var p = await Problems("output-violations", ("output", Dict(("a", 1L), ("b", 2L))), ("schema", schema));
        p.ShouldHaveSingleItem().ShouldStartWith("$");
    }

    [Fact]
    public async Task Schema_AdditionalPropertiesDefault_AllowsExtra() =>
        (await Valid(Dict(("a", 1L), ("b", 2L)), Dict(("properties", Dict(("a", Dict())))))).ShouldBeTrue();

    [Fact]
    public async Task Schema_TypeMismatchStopsFurtherChecksAtThatPath()
    {
        var p = await Problems("output-violations", ("output", "x"), ("schema", Dict(("type", "object"), ("required", L("a")))));
        p.ShouldHaveSingleItem().ShouldStartWith("$:");
    }

    [Fact]
    public async Task Schema_NonObjectOutput_FalseNotThrow() =>
        (await Valid(null, Obj(Dict(), "a"))).ShouldBeFalse();

    [Fact]
    public async Task Schema_ReadOnlyDictionaryAndTypedList_Accepted()
    {
        IReadOnlyDictionary<string, object?> output = new Dictionary<string, object?> { ["xs"] = new[] { 1, 2 } };
        var schema = Obj(Dict(("xs", Dict(("type", "array"), ("items", Dict(("type", "integer")))))), "xs");
        (await Valid(output, schema)).ShouldBeTrue();
    }

    public static TheoryData<object> BadSchemas() => new TheoryData<object>()
    {
        "object",
        Dict(("type", "thing")),
        Dict(("type", 5L)),
        Dict(("required", "a")),
        Dict(("required", L(1L))),
        Dict(("enum", "a")),
        Dict(("properties", L())),
        Dict(("properties", Dict(("a", "string")))),
        Dict(("items", L())),
        Dict(("minLength", -1L)),
        Dict(("maxItems", "3")),
        Dict(("minLength", 1.5)),
        Dict(("minimum", "1")),
        Dict(("additionalProperties", "no")),
        Dict(("pattern", 5L)),
        Dict(("pattern", "(")),
        Dict(("properties", Dict(("a", Dict(("items", Dict(("type", "bogus")))))))),
    };

    [Theory]
    [MemberData(nameof(BadSchemas))]
    public async Task Schema_Bad_InvalidSchemaViolation(object schema)
    {
        foreach (var command in new[] { "output-valid", "output-violations" })
        {
            var (r, _) = await Run(command, ("output", Dict()), ("schema", schema));
            r.Violation!.Code.ShouldBe("invalid-schema");
        }
    }

    [Fact]
    public async Task Schema_NullSchema_InvalidSchema() =>
        (await Run("output-valid", ("output", Dict()), ("schema", null))).Result.Violation!.Code.ShouldBe("invalid-schema");

    [Fact]
    public async Task Schema_BadSchemaReportedEvenWhenBranchUnused()
    {
        var schema = Dict(("properties", Dict(("never", Dict(("type", "bogus"))))));
        var (r, _) = await Run("output-valid", ("output", Dict()), ("schema", schema));
        r.Violation!.Code.ShouldBe("invalid-schema");
    }

    [Fact]
    public async Task Schema_MissingInputs_Violation()
    {
        (await Run("output-valid", ("schema", Dict()))).Result.Violation!.Code.ShouldBe("missing-input");
        (await Run("output-valid", ("output", Dict()))).Result.Violation!.Code.ShouldBe("missing-input");
    }

    // ---- write-parts ----

    private static Dictionary<string, object?> Bind(string property, string op = "set", params (string, object?)[] more) =>
        Dict([("property", property), ("part", property), ("mode", "m"), ("op", op), .. more]);

    private static async Task<(Outcome<CommandResult> Result, List<WriteOp> Ops)> Write(ItemSnapshot item, object? output, params Dictionary<string, object?>[] binds)
    {
        var buf = new Buf();
        var r = await Registry.Invoke("write-parts", new CommandContext(item, "dev", Dict(("output", output), ("binds", binds.Cast<object?>().ToList())), buf), Ct);
        return (r, buf.Ops);
    }

    private static object? Field(List<WriteOp> ops, string name) => ops.OfType<SetField>().Single(o => o.Name == name).Value;

    private static readonly Dictionary<string, object?> Mint = Dict(("key", "id"), ("prefix", "AC"), ("shorthand", "text"));

    [Fact]
    public async Task WriteParts_EachPartIsItsOwnField()
    {
        var item = Running with { Fields = Dict(("old", "x")) };
        var (r, ops) = await Write(item, Dict(("summary", "s"), ("plan", L("a", "b"))), Bind("summary"), Bind("plan"));
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        Field(ops, "summary").ShouldBe("s");
        Field(ops, "plan").ShouldBe(L("a", "b"));
        ops.OfType<SetField>().ShouldNotContain(o => o.Name == "old");
    }

    [Fact]
    public async Task WriteParts_AbsentOrNullProperty_WritesNothing()
    {
        var (r, ops) = await Write(Running, Dict(("a", null)), Bind("a"), Bind("b"));
        r.IsOk.ShouldBeTrue();
        ops.ShouldBeEmpty();
    }

    [Fact]
    public async Task WriteParts_MissingBinds_Violation()
    {
        var buf = new Buf();
        var r = await Registry.Invoke("write-parts", new CommandContext(Running, "dev", Dict(("output", Dict())), buf), Ct);
        r.Violation!.Code.ShouldBe("missing-input");
        buf.Ops.ShouldBeEmpty();
    }

    [Fact]
    public async Task WriteParts_Set_WritesTheValueAsGiven()
    {
        var (_, ops) = await Write(Running with { Fields = Dict(("estimate", 1L)) }, Dict(("estimate", 5L)), Bind("estimate"));
        Field(ops, "estimate").ShouldBe(5L);
    }

    [Fact]
    public async Task WriteParts_ConcatAndUnion_AppendToTheCurrentEntries()
    {
        var item = Running with { Fields = Dict(("tags", L("a", "b"))) };
        (Field((await Write(item, Dict(("tags", L("b", "c"))), Bind("tags", "concat"))).Ops, "tags") as IEnumerable<object?>)!.ShouldBe(["a", "b", "b", "c"]);
        (Field((await Write(item, Dict(("tags", L("b", "c"))), Bind("tags", "union"))).Ops, "tags") as IEnumerable<object?>)!.ShouldBe(["a", "b", "c"]);
    }

    [Fact]
    public async Task WriteParts_Mint_GivesNewEntriesIdsAboveEveryIdInUse()
    {
        var item = Running with { Fields = Dict(("criteria", L(Dict(("id", "AC2"), ("text", "old"))))) };
        var (r, ops) = await Write(item, Dict(("criteria", L("new", Dict(("text", "newer"))))), Bind("criteria", "concat", ("key", "id"), ("mint", Mint)));
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        var ids = ((IEnumerable<object?>)Field(ops, "criteria")!).Select(e => ((IReadOnlyDictionary<string, object?>)e!)["id"]);
        ids.ShouldBe(["AC2", "AC3", "AC4"]);
    }

    [Fact]
    public async Task WriteParts_UpsertBy_ReplacesTheSameKeyElseAppends()
    {
        var item = Running with { Fields = Dict(("criteria", L(Dict(("id", "AC1"), ("text", "one"))))) };
        var (r, ops) = await Write(item, Dict(("criteria", L(Dict(("id", "AC1"), ("text", "uno")), Dict(("id", "AC7"), ("text", "seven"))))),
            Bind("criteria", "upsert-by", ("by", "id"), ("key", "id")));
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        var texts = ((IEnumerable<object?>)Field(ops, "criteria")!).Select(e => ((IReadOnlyDictionary<string, object?>)e!)["text"]);
        texts.ShouldBe(["uno", "seven"]);
        var (refused, none) = await Write(item, Dict(("criteria", L(Dict(("id", "AC7"), ("text", "x"))))),
            Bind("criteria", "upsert-by", ("by", "id"), ("existing", true), ("key", "id")));
        refused.Violation!.Code.ShouldBe("unknown-id");
        none.ShouldBeEmpty();
    }

    // ---- create-children ----

    [Fact]
    public async Task CreateChildren_OpShapeAndDefaultParent()
    {
        var items = L(Dict(("key", "t1"), ("title", "First"), ("points", 3L)), Dict(("key", "t-2"), ("title", "Second")));
        var (r, ops) = await Run("create-children", ("items", items), ("state", "ready"));
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        ops.Count.ShouldBe(2);
        var first = ops[0].ShouldBeOfType<CreateItem>();
        first.Id.ShouldBe("us-1.t1");
        first.State.ShouldBe("ready");
        first.Fields.ShouldBe(new Dictionary<string, object?> { ["title"] = "First", ["points"] = 3L, ["parent"] = "us-1" }, ignoreOrder: true);
        first.Fields.ContainsKey("key").ShouldBeFalse();
        ops[1].ShouldBeOfType<CreateItem>().Id.ShouldBe("us-1.t-2");
    }

    [Fact]
    public async Task CreateChildren_ExplicitParent()
    {
        var (_, ops) = await Run("create-children", ("items", L(Dict(("key", "a")))), ("state", "ready"), ("parent", "epic-9"));
        var op = ops.ShouldHaveSingleItem().ShouldBeOfType<CreateItem>();
        op.Id.ShouldBe("epic-9.a");
        op.Fields["parent"].ShouldBe("epic-9");
    }

    [Fact]
    public async Task CreateChildren_EntryParentFieldOverriddenByParent()
    {
        var (_, ops) = await Run("create-children", ("items", L(Dict(("key", "a"), ("parent", "evil")))), ("state", "s"));
        ops.ShouldHaveSingleItem().ShouldBeOfType<CreateItem>().Fields["parent"].ShouldBe("us-1");
    }

    [Fact]
    public async Task CreateChildren_EmptyList_NoOps()
    {
        var (r, ops) = await Run("create-children", ("items", L()), ("state", "ready"));
        r.IsOk.ShouldBeTrue();
        ops.ShouldBeEmpty();
    }

    [Fact]
    public async Task CreateChildren_DuplicateKey_ViolationAndNoOps()
    {
        var (r, ops) = await Run("create-children", ("items", L(Dict(("key", "a")), Dict(("key", "b")), Dict(("key", "a")))), ("state", "s"));
        r.Violation!.Code.ShouldBe("duplicate-key");
        ops.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task CreateChildren_MissingOrBlankKey_ViolationAndNoOps(string? key)
    {
        var entry = key is null ? Dict(("title", "x")) : Dict(("key", key));
        var (r, ops) = await Run("create-children", ("items", L(Dict(("key", "ok")), entry)), ("state", "s"));
        r.Violation!.Code.ShouldBe("missing-key");
        ops.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("a.b")]
    [InlineData("a b")]
    [InlineData("a/b")]
    [InlineData("é")]
    public async Task CreateChildren_BadKeyCharacters_Violation(string key)
    {
        var (r, ops) = await Run("create-children", ("items", L(Dict(("key", key)))), ("state", "s"));
        r.Violation!.Code.ShouldBe("invalid-key");
        ops.ShouldBeEmpty();
    }

    [Fact]
    public async Task CreateChildren_BadShapes_Violation()
    {
        (await Run("create-children", ("items", "x"), ("state", "s"))).Result.Violation!.Code.ShouldBe("invalid-input");
        (await Run("create-children", ("items", L("x")), ("state", "s"))).Result.Violation!.Code.ShouldBe("invalid-input");
        (await Run("create-children", ("state", "s"))).Result.Violation!.Code.ShouldBe("missing-input");
        (await Run("create-children", ("items", L()))).Result.Violation!.Code.ShouldBe("missing-input");
    }

    // ---- review-coverage ----

    private static Task<bool> Covered(object? met, object? unmet, object? reasons, params string[] criteria) =>
        Flag("review-coverage", ("criteria", L(criteria.Cast<object?>().ToArray())), ("met", met), ("unmet", unmet), ("reasons", reasons));

    private static Task<IReadOnlyList<string>> ReviewProblems(object? met, object? unmet, object? reasons, params string[] criteria) =>
        Problems("review-problems", ("criteria", L(criteria.Cast<object?>().ToArray())), ("met", met), ("unmet", unmet), ("reasons", reasons));

    [Fact]
    public async Task Review_Clean_True()
    {
        (await Covered(L("ac1"), L("ac2"), Dict(("ac2", "not done")), "ac1", "ac2")).ShouldBeTrue();
        (await ReviewProblems(L("ac1"), L("ac2"), Dict(("ac2", "not done")), "ac1", "ac2")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Review_AllMetNoReasons_True() =>
        (await Covered(L("ac1", "ac2"), L(), Dict(), "ac1", "ac2")).ShouldBeTrue();

    [Fact]
    public async Task Review_Unknown_False()
    {
        (await Covered(L("ac1", "zzz"), L(), Dict(), "ac1")).ShouldBeFalse();
        (await ReviewProblems(L("ac1", "zzz"), L(), Dict(), "ac1")).ShouldHaveSingleItem().ShouldContain("unknown criterion 'zzz'");
    }

    [Fact]
    public async Task Review_UnknownInUnmet_False() =>
        (await Covered(L("ac1"), L("zzz"), Dict(("zzz", "why")), "ac1")).ShouldBeFalse();

    [Fact]
    public async Task Review_DuplicateInMet_False()
    {
        (await Covered(L("ac1", "ac1"), L(), Dict(), "ac1")).ShouldBeFalse();
        (await ReviewProblems(L("ac1", "ac1"), L(), Dict(), "ac1")).ShouldHaveSingleItem().ShouldContain("twice in met");
    }

    [Fact]
    public async Task Review_DuplicateInUnmet_False() =>
        (await Covered(L(), L("ac1", "ac1"), Dict(("ac1", "r")), "ac1")).ShouldBeFalse();

    [Fact]
    public async Task Review_InBoth_False()
    {
        (await Covered(L("ac1"), L("ac1"), Dict(("ac1", "r")), "ac1")).ShouldBeFalse();
        (await ReviewProblems(L("ac1"), L("ac1"), Dict(("ac1", "r")), "ac1")).ShouldContain(p => p.Contains("both met and unmet"));
    }

    [Fact]
    public async Task Review_Uncovered_False()
    {
        (await Covered(L("ac1"), L(), Dict(), "ac1", "ac2")).ShouldBeFalse();
        (await ReviewProblems(L("ac1"), L(), Dict(), "ac1", "ac2")).ShouldHaveSingleItem().ShouldContain("'ac2' is neither");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Review_UnmetWithoutReason_False(string? reason)
    {
        var reasons = reason is null ? Dict() : Dict(("ac1", reason));
        (await Covered(L(), L("ac1"), reasons, "ac1")).ShouldBeFalse();
        (await ReviewProblems(L(), L("ac1"), reasons, "ac1")).ShouldHaveSingleItem().ShouldContain("has no reason");
    }

    [Fact]
    public async Task Review_ReasonForMet_False()
    {
        (await Covered(L("ac1"), L(), Dict(("ac1", "extra")), "ac1")).ShouldBeFalse();
        (await ReviewProblems(L("ac1"), L(), Dict(("ac1", "extra")), "ac1")).ShouldHaveSingleItem().ShouldContain("met criterion 'ac1' has a reason");
    }

    [Fact]
    public async Task Review_NullMetAndReasons_TreatedAsEmpty() =>
        (await Covered(null, L("ac1"), Dict(("ac1", "r")), "ac1")).ShouldBeTrue();

    [Fact]
    public async Task Review_MissingInputsAndBadShapes_Violation()
    {
        (await Run("review-coverage", ("criteria", L("a")), ("met", L()))).Result.Violation!.Code.ShouldBe("missing-input");
        (await Run("review-coverage", ("criteria", L("a")), ("met", L("a")), ("unmet", L()), ("reasons", "x"))).Result.Violation!.Code.ShouldBe("invalid-input");
        (await Run("review-coverage", ("criteria", 5L), ("met", L()), ("unmet", L()))).Result.Violation!.Code.ShouldBe("invalid-input");
    }

    [Fact]
    public async Task Review_ReasonsOptional()
    {
        var (r, _) = await Run("review-coverage", ("criteria", L("a")), ("met", L("a")), ("unmet", L()));
        r.Value!.Value.ShouldBe(true);
    }

    // ---- end to end: submit with gated output ----

    private const string Yaml = """
        initial: in-progress
        states: [in-progress, in-review]
        actions:
          - name: submit-analysis
            from: in-progress
            on: { event: submit, data: { trigger: submit } }
            roles: [dev]
            if:
              command: output-valid
              inputs:
                output: "$output"
                schema:
                  type: object
                  required: [summary, findings]
                  properties:
                    summary: { type: string, minLength: 3 }
                    findings:
                      type: array
                      minItems: 1
                      items:
                        type: object
                        required: [file, severity]
                        properties:
                          file: { type: string }
                          severity: { enum: [low, high] }
            before:
              - { command: output-violations, inputs: { output: "$output", schema: { type: object } }, as: problems }
            do:
              - command: write-parts
                inputs:
                  output: "$output"
                  binds:
                    - { property: summary, part: summary, mode: replace, op: set }
                    - { property: findings, part: findings, mode: replace, op: set }
              - { command: transition, inputs: { to: in-review } }
          - name: submit-broken-schema
            from: in-progress
            on: { event: submit, data: { trigger: broken } }
            roles: [dev]
            if: { command: output-valid, inputs: { output: "$output", schema: { type: bogus } } }
            do:
              - { command: transition, inputs: { to: in-review } }
        """;

    private static (PlanningEngine Engine, InMemoryStateStore Store) World()
    {
        var loaded = new YamlDefinitionLoader([new OutputCommands(), new OutputWriteCommands(new SystemClock())]).Load(Yaml);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Message);
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("us-1", "in-progress", Dict(), 0));
        return (EngineRig.Create(store, loaded.Value!.Registry, loaded.Value.Actions), store);
    }

    private static Event Submit(object? output, string trigger = "submit") =>
        new("submit", "us-1", "dev", Dict(("trigger", trigger), ("output", output)));

    [Fact]
    public async Task EndToEnd_ValidOutput_StoresPartsAndTransitions()
    {
        var (engine, store) = World();
        var findings = L(Dict(("file", "a.cs"), ("severity", "high")));
        var r = await engine.Fire(Submit(Dict(("summary", "looks fine"), ("findings", findings), ("ignored", 1L))), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        var item = (await store.Get("us-1", Ct))!;
        item.State.ShouldBe("in-review");
        item.Fields["summary"].ShouldBe("looks fine");
        item.Fields["findings"].ShouldBe(findings);
        item.Fields.ShouldNotContainKey("ignored");
    }

    [Fact]
    public async Task EndToEnd_InvalidOutput_BlocksTransition()
    {
        var (engine, store) = World();
        var bad = Dict(("summary", "ok"), ("findings", L(Dict(("file", "a.cs"), ("severity", "urgent")))));
        var r = await engine.Fire(Submit(bad), Ct);
        r.Violation!.Code.ShouldBe("schema-invalid");
        var item = (await store.Get("us-1", Ct))!;
        item.State.ShouldBe("in-progress");
        item.Token.ShouldBe(0);
        item.Fields.ShouldNotContainKey("summary");
    }

    [Fact]
    public async Task EndToEnd_MissingRequired_BlocksTransition()
    {
        var (engine, store) = World();
        var r = await engine.Fire(Submit(Dict(("summary", "fine"))), Ct);
        r.Violation!.Code.ShouldBe("schema-invalid");
        (await store.Get("us-1", Ct))!.State.ShouldBe("in-progress");
    }

    [Fact]
    public async Task EndToEnd_BadSchema_SurfacesInvalidSchema()
    {
        var (engine, store) = World();
        var r = await engine.Fire(Submit(Dict(), "broken"), Ct);
        r.Violation!.Code.ShouldBe("invalid-schema");
        (await store.Get("us-1", Ct))!.State.ShouldBe("in-progress");
    }
}
