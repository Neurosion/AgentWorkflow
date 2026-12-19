using LateApexEarlySpeed.Json.Schema;
using LateApexEarlySpeed.Json.Schema.Common;
using LateApexEarlySpeed.Json.Schema.Keywords;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Pins how the schema library reports anyOf/oneOf in its flat error list. The branch filter in OutputSchema is built on exactly these facts:
// a failed combinator emits its own error ahead of its branch errors; a passed one emits only the errors of the branches it did not take.
public class OutputLibraryCharacterizationTests
{
    private static readonly JsonValidatorOptions Options = new() { DefaultDialect = DialectKind.Draft202012 };
    private static readonly JsonSchemaOptions ListAll = new() { OutputFormat = OutputFormat.List };

    private const string AnyOf = """{"anyOf":[{"type":"string"},{"type":"object"}]}""";
    private const string OneOf = """{"oneOf":[{"type":"string"},{"type":"object"}]}""";
    private const string Nested = """{"oneOf":[{"type":"string"},{"type":"object","properties":{"a":{"anyOf":[{"type":"string"},{"type":"array"}]}},"required":["a"]}]}""";
    private const string Twice = """{"oneOf":[{"type":"string"},{"type":"string","minLength":1}]}""";
    private const string Items = """{"type":"object","properties":{"u":{"type":"string"},"c":{"type":"array","items":{"oneOf":[{"type":"string"},{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}]}}}}""";

    // keyword | keyword location | instance location | message
    private static string[] Errors(string schema, string value)
    {
        var result = new JsonValidator(schema, Options).Validate(value, ListAll);
        var lines = (result.ValidationErrors ?? []).Select(e => $"{e.Keyword}|{e.RelativeKeywordLocation}|{e.InstanceLocation}|{e.ErrorMessage}").ToArray();
        return lines;
    }

    [Fact]
    public void TC1_a_passed_anyOf_still_lists_the_error_of_the_branch_not_taken() =>
        Errors(AnyOf, "\"x\"").ShouldBe(["type|/anyOf/1/type||Expected type(s): 'Object' but actual is 'String'"]);

    [Fact]
    public void TC2_a_failed_combinator_lists_its_own_error_before_its_branch_errors()
    {
        Errors(AnyOf, "5").ShouldBe(
        [
            "anyOf|/anyOf||Instance failed validation against all sub-schemas",
            "type|/anyOf/0/type||Expected type(s): 'String' but actual is 'Number'",
            "type|/anyOf/1/type||Expected type(s): 'Object' but actual is 'Number'",
        ]);
        Errors(OneOf, "5").ShouldBe(
        [
            "oneOf|/oneOf||Instance failed validation against all schemas",
            "type|/oneOf/0/type||Expected type(s): 'String' but actual is 'Number'",
            "type|/oneOf/1/type||Expected type(s): 'Object' but actual is 'Number'",
        ]);
    }

    [Fact]
    public void TC3_nested_combinators_keep_their_own_keyword_paths_and_instance_locations()
    {
        Errors(Nested, """{"a":5}""").ShouldBe(
        [
            "oneOf|/oneOf||Instance failed validation against all schemas",
            "type|/oneOf/0/type||Expected type(s): 'String' but actual is 'Object'",
            "anyOf|/oneOf/1/properties/a/anyOf|/a|Instance failed validation against all sub-schemas",
            "type|/oneOf/1/properties/a/anyOf/0/type|/a|Expected type(s): 'String' but actual is 'Number'",
            "type|/oneOf/1/properties/a/anyOf/1/type|/a|Expected type(s): 'Array' but actual is 'Number'",
        ]);
        Errors(Nested, """{"a":"x"}""").ShouldBe(
        [
            "type|/oneOf/0/type||Expected type(s): 'String' but actual is 'Object'",
            "type|/oneOf/1/properties/a/anyOf/1/type|/a|Expected type(s): 'Array' but actual is 'String'",
        ]);
        Errors(Nested, "\"s\"").ShouldBe(["type|/oneOf/1/type||Expected type(s): 'Object' but actual is 'String'"]);
    }

    [Fact]
    public void TC4_a_oneOf_with_two_matches_reports_only_its_own_error() =>
        Errors(Twice, "\"x\"").ShouldBe(["oneOf|/oneOf||More than one schema validate instance"]);

    [Fact]
    public void TC5_items_combinators_report_per_entry_instance_locations()
    {
        Errors(Items, """{"u":["a"],"c":["x",5,{"text":"y"},{}]}""").ShouldBe(
        [
            "type|/properties/u/type|/u|Expected type(s): 'String' but actual is 'Array'",
            "type|/properties/c/items/oneOf/1/type|/c/0|Expected type(s): 'Object' but actual is 'String'",
            "oneOf|/properties/c/items/oneOf|/c/1|Instance failed validation against all schemas",
            "type|/properties/c/items/oneOf/0/type|/c/1|Expected type(s): 'String' but actual is 'Number'",
            "type|/properties/c/items/oneOf/1/type|/c/1|Expected type(s): 'Object' but actual is 'Number'",
            "type|/properties/c/items/oneOf/0/type|/c/2|Expected type(s): 'String' but actual is 'Object'",
            "oneOf|/properties/c/items/oneOf|/c/3|Instance failed validation against all schemas",
            "type|/properties/c/items/oneOf/0/type|/c/3|Expected type(s): 'String' but actual is 'Object'",
            "required|/properties/c/items/oneOf/1/required|/c/3|Instance does not contain required property 'text'",
        ]);
    }
}
