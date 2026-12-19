using Shouldly;
namespace AgentWorkflow.Core.Tests;

public class OutputSchemaKeywordTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Buf : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }

    private static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static List<object?> L(params object?[] xs) => [.. xs];

    private static readonly ICommandRegistry Registry = CommandRegistry.Build([new BuiltIns(), new OutputCommands()]).Value!;

    private static async Task<Outcome<CommandResult>> Run(object? output, object? schema)
    {
        var item = new ItemSnapshot("us-1", "in-progress", Dict(), 0);
        return await Registry.Invoke("output-violations", new CommandContext(item, "dev", Dict(("output", output), ("schema", schema)), new Buf()), Ct);
    }

    private static async Task<IReadOnlyList<string>> Problems(object? output, object? schema)
    {
        var r = await Run(output, schema);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return (IReadOnlyList<string>)r.Value!.Value!;
    }

    private static async Task<string> Refused(object? schema)
    {
        var r = await Run(Dict(), schema);
        r.Violation!.Code.ShouldBe("invalid-schema");
        return r.Violation.Message;
    }

    // The library owns keyword semantics and the wording of its messages. These cover the seam: values in, "$.path: problem" out.

    [Fact]
    public async Task Problems_UsePathFormAndEveryFailureIsListed()
    {
        var schema = Dict(
            ("type", "object"),
            ("required", L("a", "b")),
            ("properties", Dict(("c", Dict(("type", "string"))), ("d", Dict(("type", "array"), ("items", Dict(("minimum", 3L))))))));
        var problems = await Problems(Dict(("c", 1L), ("d", L(5L, 1L))), schema);
        problems.Count.ShouldBe(4);
        problems.ShouldContain(m => m.StartsWith("$:", StringComparison.Ordinal) && m.Contains("'a'"));
        problems.ShouldContain(m => m.StartsWith("$:", StringComparison.Ordinal) && m.Contains("'b'"));
        problems.ShouldContain(m => m.StartsWith("$.c:", StringComparison.Ordinal));
        problems.ShouldContain(m => m.StartsWith("$.d[1]:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidValue_HasNoProblems() =>
        (await Problems(Dict(("a", "x"), ("n", L(1L, 2.5, true, null))), Dict(("required", L("a"))))).ShouldBeEmpty();

    [Theory]
    [InlineData("$schema", "https://json-schema.org/draft/2020-12/schema")]
    [InlineData("$id", "urn:x")]
    [InlineData("$comment", "c")]
    [InlineData("title", "T")]
    [InlineData("description", "D")]
    [InlineData("deprecated", true)]
    public async Task Annotations_DoNotChangeTheVerdict(string keyword, object value)
    {
        var schema = Dict((keyword, value), ("type", "object"), ("required", L("a")));
        (await Problems(Dict(), schema)).ShouldHaveSingleItem().ShouldContain("'a'");
        (await Problems(Dict(("a", 1L)), schema)).ShouldBeEmpty();
    }

    [Fact]
    public async Task SpecKeywordsTheOldSubsetLacked_Work()
    {
        var dependent = Dict(("dependentRequired", Dict(("a", L("b")))));
        (await Problems(Dict(("a", 1L), ("b", 1L)), dependent)).ShouldBeEmpty();
        (await Problems(Dict(("a", 1L)), dependent)).ShouldHaveSingleItem();
        var byPattern = Dict(("patternProperties", Dict(("^x-", Dict(("type", "integer"))))));
        (await Problems(Dict(("x-n", "s")), byPattern)).ShouldHaveSingleItem().ShouldStartWith("$.x-n:");
        (await Problems(Dict(("toolongname", 1L)), Dict(("propertyNames", Dict(("maxLength", 5L)))))).ShouldNotBeEmpty();
        (await Problems(3L, Dict(("multipleOf", 2L)))).ShouldHaveSingleItem();
        (await Problems(4L, Dict(("multipleOf", 2L)))).ShouldBeEmpty();
    }

    [Fact]
    public async Task RecursiveRef_IsAllowed()
    {
        var schema = Dict(
            ("$ref", "#/$defs/node"),
            ("$defs", Dict(("node", Dict(("type", "object"), ("properties", Dict(("child", Dict(("$ref", "#/$defs/node"))))))))));
        (await Problems(Dict(("child", Dict(("child", Dict())))), schema)).ShouldBeEmpty();
        (await Problems(Dict(("child", Dict(("child", 1L)))), schema)).ShouldHaveSingleItem().ShouldStartWith("$.child.child:");
    }

    [Fact]
    public async Task Pattern_IsUnanchoredLikeTheSpec()
    {
        var schema = Dict(("properties", Dict(("id", Dict(("pattern", "[a-z]+"))))));
        (await Problems(Dict(("id", "123abc456")), schema)).ShouldBeEmpty();
        (await Problems(Dict(("id", "123")), schema)).ShouldHaveSingleItem().ShouldStartWith("$.id:");
        (await Problems(Dict(("id", "ab1")), Dict(("properties", Dict(("id", Dict(("pattern", "^[a-z]+$")))))))).ShouldHaveSingleItem().ShouldStartWith("$.id:");
        (await Problems("  ", Dict(("pattern", "\\S")))).ShouldHaveSingleItem();
        (await Problems(" x ", Dict(("pattern", "\\S")))).ShouldBeEmpty();
    }

    [Fact]
    public async Task Pattern_IgnoresNonStrings() =>
        (await Problems(5L, Dict(("pattern", "^a$")))).ShouldBeEmpty();

    [Fact]
    public async Task Pattern_Invalid_IsInvalidSchemaAtItsPath() =>
        (await Refused(Dict(("properties", Dict(("a", Dict(("pattern", "(")))))))).ShouldStartWith("$.properties.a.pattern:");

    [Fact]
    public async Task Pattern_Catastrophic_TimesOutAsAProblem()
    {
        var problems = await Problems(new string('a', 40) + "!", Dict(("pattern", "^(a+)+$")));
        problems.ShouldHaveSingleItem().ShouldContain("did not finish");
    }

    [Theory]
    [InlineData("date", "2026-10-28", "2026-13-01")]
    [InlineData("date-time", "2026-10-28T10:00:00Z", "2026-10-28")]
    [InlineData("uri", "https://example.com/a?b=1", "not a uri")]
    [InlineData("email", "a@b.co", "no-at-sign")]
    [InlineData("uuid", "123e4567-e89b-12d3-a456-426614174000", "nope")]
    public async Task Format_IsAsserted_NotJustAnnotated(string format, string good, string bad)
    {
        var schema = Dict(("format", format));
        (await Problems(good, schema)).ShouldBeEmpty();
        (await Problems(bad, schema)).ShouldHaveSingleItem().ShouldStartWith("$:");
        (await Problems(5L, schema)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Format_UnknownName_IsIgnored() =>
        (await Problems("anything", Dict(("format", "no-such-format")))).ShouldBeEmpty();

    private static Dictionary<string, object?> WithDefs(object? properties, params (string, object?)[] defs) =>
        Dict(("type", "object"), ("properties", properties), ("$defs", Dict(defs)));

    [Fact]
    public async Task Ref_ResolvesLocalDef_ForPropertiesAndItems()
    {
        var schema = WithDefs(
            Dict(("one", Dict(("$ref", "#/$defs/id"))), ("many", Dict(("type", "array"), ("items", Dict(("$ref", "#/$defs/id")))))),
            ("id", Dict(("type", "string"), ("minLength", 2L))));
        (await Problems(Dict(("one", "ab"), ("many", L("cd"))), schema)).ShouldBeEmpty();
        var bad = await Problems(Dict(("one", "a"), ("many", L("cd", 3L))), schema);
        bad.Count.ShouldBe(2);
        bad.ShouldContain(m => m.StartsWith("$.one:", StringComparison.Ordinal));
        bad.ShouldContain(m => m.StartsWith("$.many[1]:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ref_SiblingKeywordsStillApply()
    {
        var schema = WithDefs(Dict(("a", Dict(("$ref", "#/$defs/s"), ("maxLength", 3L)))), ("s", Dict(("type", "string"), ("minLength", 2L))));
        (await Problems(Dict(("a", "abcd")), schema)).ShouldHaveSingleItem();
        (await Problems(Dict(("a", "a")), schema)).ShouldHaveSingleItem();
        (await Problems(Dict(("a", "abc")), schema)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("#/$defs/missing", "does not resolve")]
    [InlineData("#/definitions/x", "does not resolve")]
    [InlineData("#/$defs/a/b", "does not resolve")]
    [InlineData("#nope", "no such anchor")]
    [InlineData("https://example.com/s.json", "leaves the schema")]
    [InlineData("http://127.0.0.1:9/s.json", "leaves the schema")]
    [InlineData("file:///C:/Windows/win.ini", "leaves the schema")]
    [InlineData("other.json", "leaves the schema")]
    [InlineData("//host/share/s.json", "leaves the schema")]
    public async Task Ref_OutsideOrUnresolved_IsInvalidSchema(string reference, string expected)
    {
        var schema = WithDefs(Dict(("a", Dict(("$ref", reference)))), ("a", Dict(("type", "string"))));
        var message = await Refused(schema);
        message.ShouldStartWith("$.properties.a.$ref:");
        message.ShouldContain(expected);
    }

    [Fact]
    public async Task Ref_InAnUnreachedBranch_IsStillRefused() =>
        (await Refused(Dict(("if", Dict(("const", 1L))), ("then", Dict(("$ref", "https://example.com/s.json")))))).ShouldContain("leaves the schema");

    [Fact]
    public async Task Ref_NonString_IsInvalidSchema() =>
        (await Refused(Dict(("$ref", 5L)))).ShouldStartWith("$.$ref:");

    [Fact]
    public async Task Ref_Anchor_Resolves()
    {
        var schema = Dict(("properties", Dict(("a", Dict(("$ref", "#word"))))), ("$defs", Dict(("w", Dict(("$anchor", "word"), ("type", "string"))))));
        (await Problems(Dict(("a", "x")), schema)).ShouldBeEmpty();
        (await Problems(Dict(("a", 1L)), schema)).ShouldHaveSingleItem().ShouldStartWith("$.a:");
    }

    [Fact]
    public async Task Ref_PureLoop_IsInvalidSchemaNotAHang() =>
        (await Refused(Dict(("$ref", "#/$defs/a"), ("$defs", Dict(("a", Dict(("$ref", "#/$defs/a")))))))).ShouldNotBeNullOrEmpty();

    [Theory]
    [InlineData("type", "bogus")]
    [InlineData("minLength", -1L)]
    [InlineData("required", "a")]
    [InlineData("uniqueItems", "yes")]
    [InlineData("format", 5L)]
    [InlineData("minProperties", -1L)]
    public async Task BadKeywordArgument_IsInvalidSchemaAtItsPath(string key, object value) =>
        (await Refused(Dict(("properties", Dict(("a", Dict((key, value)))))))).ShouldStartWith($"$.properties.a.{key}:");

    [Theory]
    [InlineData("allOf")]
    [InlineData("anyOf")]
    [InlineData("oneOf")]
    public async Task Combinator_NotAListOfSchemas_IsInvalidSchema(string key)
    {
        (await Refused(Dict((key, L())))).ShouldStartWith($"$.{key}:");
        (await Refused(Dict((key, L(Dict(("type", "bogus"))))))).ShouldStartWith($"$.{key}[0].type:");
    }

    [Fact]
    public async Task SchemaThatIsNotAnObjectOrBoolean_IsInvalidSchema()
    {
        (await Refused("x")).ShouldStartWith("$:");
        (await Refused(L())).ShouldStartWith("$:");
    }

    [Fact]
    public async Task BooleanSchemas_Work()
    {
        (await Problems(1L, true)).ShouldBeEmpty();
        (await Problems(1L, false)).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("""{"type": "bogus"}""", "$.type")]
    [InlineData("""{"properties": {"a": {"$ref": "#/$defs/nope"}}}""", "does not resolve")]
    [InlineData("""{"properties": {"a": {"$ref": "https://example.com/s.json"}}}""", "leaves the schema")]
    [InlineData("""{"properties": {"a": {"pattern": "("}}}""", "$.properties.a.pattern")]
    public void Loader_RejectsAnUnusableSchemaFileAtLoadTime(string json, string expected)
    {
        var dir = Directory.CreateTempSubdirectory("schemas").FullName;
        File.WriteAllText(Path.Combine(dir, "s.json"), json);
        var r = new ProductYamlLoader([new OutputCommands()], schemaRoot: dir)
            .Load("types: {t: {initial: a, states: {a: {actions: {go: {roles: [x], output: {schema: s.json}}}}}}}");
        r.Violation!.Code.ShouldBe("invalid-value");
        r.Violation.Message.ShouldContain(expected);
    }

    [Fact]
    public void Loader_AcceptsAnnotatedPatternedRefSchema()
    {
        var dir = Directory.CreateTempSubdirectory("schemas").FullName;
        File.WriteAllText(Path.Combine(dir, "s.json"),
            """{"$schema": "https://json-schema.org/draft/2020-12/schema", "title": "t", "type": "object", "additionalProperties": false, "properties": {"a": {"$ref": "#/$defs/id"}}, "$defs": {"id": {"type": "string", "pattern": "^[a-z]+$", "description": "d"}}}""");
        new ProductYamlLoader([new OutputCommands()], schemaRoot: dir)
            .Load("types: {t: {initial: a, states: {a: {actions: {go: {roles: [x], output: {schema: s.json}}}}}}}").IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task ValuesOfEveryYamlShape_Validate()
    {
        IReadOnlyDictionary<string, object?> map = new Dictionary<string, object?> { ["xs"] = new[] { 1, 2 }, ["d"] = 1.5m, ["f"] = 2.5f, ["u"] = 7UL };
        var schema = Dict(("properties", Dict(("xs", Dict(("items", Dict(("type", "integer"))))), ("d", Dict(("type", "number"))), ("u", Dict(("type", "integer"))))));
        (await Problems(map, schema)).ShouldBeEmpty();
    }

    [Fact]
    public async Task UnknownKeyword_AtRoot_IsRefused() =>
        (await Refused(Dict(("minLenght", 3L)))).ShouldBe("$: unknown keyword 'minLenght'");

    [Fact]
    public async Task UnknownKeyword_InProperties_IsRefused() =>
        (await Refused(Dict(("properties", Dict(("a", Dict(("type", "string"), ("minLenght", 3L)))))))).ShouldBe("$.properties.a: unknown keyword 'minLenght'");

    [Fact]
    public async Task UnknownKeyword_InItems_IsRefused() =>
        (await Refused(Dict(("items", Dict(("requird", L("a"))))))).ShouldBe("$.items: unknown keyword 'requird'");

    [Fact]
    public async Task UnknownKeyword_InAllOf_IsRefused() =>
        (await Refused(Dict(("allOf", L(Dict(("type", "object")), Dict(("propertes", Dict()))))))).ShouldBe("$.allOf[1]: unknown keyword 'propertes'");

    [Fact]
    public async Task UnknownKeyword_InDefs_IsRefused() =>
        (await Refused(Dict(("$defs", Dict(("a", Dict(("tpye", "string"))))), ("$ref", "#/$defs/a")))).ShouldBe("$.$defs.a: unknown keyword 'tpye'");

    [Fact]
    public async Task KeywordLookingKeys_InData_AreNotFlagged()
    {
        var schema = Dict(
            ("enum", L(Dict(("minLenght", 1L)), "x")),
            ("const", null),
            ("default", Dict(("bogus", 1L))),
            ("examples", L(Dict(("bogus", 1L)))),
            ("properties", Dict(("type", Dict(("type", "string"))), ("bogus", Dict()))),
            ("patternProperties", Dict(("^x", Dict(("type", "string"))))),
            ("dependentRequired", Dict(("bogus", L("type")))));
        _ = await Problems(Dict(("type", "t")), schema); // accepted: not refused as invalid-schema
        (await Problems(Dict(("bogus", 1L)), Dict(("const", Dict(("bogus", 1L)))))).ShouldBeEmpty();
    }

    // Error filtering once rescanned every error per error (cubic): 400 wrong entries took ~30s. The bound is generous; only a regression to superlinear scans exceeds it.
    private const int WrongEntries = 1000;

    [Fact(Timeout = 60_000)]
    public async Task ManyEntriesFittingNoShape_AreReportedOneLineEachWithoutStalling()
    {
        var schema = Dict(("type", "object"), ("properties", Dict(("criteria", Dict(("type", "array"), ("items", Dict(("anyOf", L(Dict(("type", "string")), Dict(("type", "object")))))))))));
        var wrong = Enumerable.Range(0, WrongEntries).Select(i => (object?)(long)i).ToList();

        var problems = await Task.Run(() => Problems(Dict(("criteria", wrong)), schema), TestContext.Current.CancellationToken);

        problems.Count.ShouldBe(WrongEntries);
        problems[0].ShouldBe("$.criteria[0]: fits none of its accepted shapes: Expected type(s): 'String' but actual is 'Number' | Expected type(s): 'Object' but actual is 'Number'");
        problems[^1].ShouldStartWith($"$.criteria[{WrongEntries - 1}]: fits none of its accepted shapes:");
    }
}
