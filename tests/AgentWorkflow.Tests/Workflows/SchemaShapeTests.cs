using System.Text.Json;
using AgentWorkflow.Application.Workflows;
using Shouldly;

namespace AgentWorkflow.Tests.Workflows;

public class SchemaShapeTests
{
    private static string Render(string schema)
    {
        using var document = JsonDocument.Parse(schema);
        return SchemaShape.Render(document.RootElement);
    }

    private static string Lines(params string[] lines) => string.Join('\n', lines);

    [Fact]
    public void Shape_covers_nested_objects_arrays_enums_optionality_and_descriptions()
    {
        var shape = Render("""
            {
              "type": "object",
              "required": ["title", "tags"],
              "properties": {
                "title": {"type": "string", "description": "Short name."},
                "kind": {"enum": ["bug", "feature"], "description": "What it is."},
                "owner": {
                  "type": "object",
                  "description": "Who.",
                  "required": ["name"],
                  "properties": {"name": {"type": "string", "description": "Full name."}, "email": {"type": "string"}}
                },
                "tags": {
                  "type": "array",
                  "items": {"type": "object", "required": ["label"], "properties": {"label": {"type": "string", "description": "Tag text."}}}
                }
              }
            }
            """);

        shape.ShouldBe(Lines(
            "title: string  # Short name.",
            "kind?: \"bug\" | \"feature\"  # What it is.",
            "owner?: {  # Who.",
            "  name: string  # Full name.",
            "  email?: string",
            "}",
            "tags: {",
            "  label: string  # Tag text.",
            "}[]"));
    }

    [Fact]
    public void Scalar_and_array_constraints_follow_the_type()
    {
        var shape = Render("""
            {
              "type": "object",
              "properties": {
                "list": {"type": "array", "minItems": 1, "items": {"type": "string"}},
                "empty": {"type": "array", "minItems": 0, "items": {"type": "string"}},
                "code": {"type": "string", "pattern": "^[a-z]+$"},
                "when": {"type": "string", "format": "date-time"},
                "count": {"type": "integer", "minimum": 1, "maximum": 5},
                "name": {"type": "string", "minLength": 1, "maxLength": 80},
                "floor": {"type": "number", "minimum": 0},
                "all": {"type": "string", "pattern": "\\S", "format": "email", "maxLength": 9}
              }
            }
            """);

        shape.ShouldBe(Lines(
            "list?: string[1+]",
            "empty?: string[]",
            "code?: string /^[a-z]+$/",
            "when?: string format:date-time",
            "count?: integer (1..5)",
            "name?: string (1..80)",
            "floor?: number (0..)",
            "all?: string /\\S/ format:email (..9)"));
    }

    [Theory]
    [InlineData("""{"type": "object", "properties": {"a": {"type": "string"}}, "additionalProperties": {"type": "string"}}""", "a?: string\n*: string")]
    [InlineData("""{"type": "object", "properties": {"a": {"type": "string"}}, "additionalProperties": false}""", "a?: string")]
    [InlineData("""{"type": "object", "properties": {"a": {"type": "string"}}}""", "a?: string")]
    [InlineData("""{"type": "object", "properties": {"s": {"type": "object", "additionalProperties": {"type": "integer"}}}}""", "s?: {\n  *: integer\n}")]
    public void Only_an_additional_properties_schema_opens_an_object(string schema, string expected) =>
        Render(schema).ShouldBe(expected);

    [Fact]
    public void Scalar_alternatives_join_on_one_line()
    {
        Render("""{"oneOf": [{"type": "string"}, {"type": "integer"}]}""").ShouldBe("string | integer");
        Render("""{"anyOf": [{"type": "string"}, {"type": "null"}]}""").ShouldBe("string | null");
    }

    [Fact]
    public void Object_alternatives_render_as_indented_blocks()
    {
        var shape = Render("""
            {
              "type": "object",
              "properties": {
                "v": {"anyOf": [
                  {"type": "object", "properties": {"a": {"type": "string"}}},
                  {"type": "object", "properties": {"b": {"type": "integer"}}}
                ]}
              }
            }
            """);

        shape.ShouldBe(Lines("v?: {", "  a?: string", "} | {", "  b?: integer", "}"));
    }

    [Fact]
    public void Root_one_of_required_sets_render_as_a_trailing_line()
    {
        var shape = Render("""
            {
              "type": "object",
              "properties": {
                "items": {"type": "array", "items": {"type": "string"}},
                "children": {"type": "array", "items": {"type": "string"}}
              },
              "oneOf": [{"required": ["items"]}, {"required": ["children"]}]
            }
            """);

        shape.ShouldBe(Lines("items?: string[]", "children?: string[]", "one of required: items | children"));
    }

    [Fact]
    public void Refs_inline_same_document_targets_stop_at_cycles_and_name_foreign_uris()
    {
        var shape = Render("""
            {
              "type": "object",
              "properties": {
                "t": {"$ref": "#/$defs/text"},
                "node": {"$ref": "#/$defs/node"},
                "ext": {"$ref": "other.json#/x"}
              },
              "$defs": {
                "text": {"type": "string", "pattern": "\\S", "description": "Text."},
                "node": {"type": "object", "properties": {"next": {"$ref": "#/$defs/node"}}}
              }
            }
            """);

        shape.ShouldBe(Lines(
            "t?: string /\\S/  # Text.",
            "node?: {",
            "  next?: <node>",
            "}",
            "ext?: other.json#/x"));
    }

    [Fact]
    public void Pure_ref_cycle_renders_instead_of_overflowing_the_stack()
    {
        var shape = Render("""
            {
              "type": "object",
              "properties": {"p": {"$ref": "#/$defs/a"}},
              "$defs": {
                "a": {"$ref": "#/$defs/b"},
                "b": {"$ref": "#/$defs/a"}
              }
            }
            """);

        shape.ShouldBe(Lines("p?: <a>"));
    }

    [Fact]
    public void Self_ref_renders_instead_of_overflowing_the_stack()
    {
        var shape = Render("""
            {
              "type": "object",
              "properties": {"p": {"$ref": "#/$defs/x"}, "q": {"$ref": "#"}},
              "$defs": {"x": {"$ref": "#/$defs/x"}}
            }
            """);

        shape.ShouldBe(Lines(
            "p?: <x>",
            "q?: {",
            "  p?: <x>",
            "  q?: <#>",
            "}"));
    }

    [Theory]
    [InlineData("""{"const": "flag"}""", "\"flag\"")]
    [InlineData("""{"const": 3}""", "3")]
    [InlineData("""{"type": ["string", "null"]}""", "string | null")]
    [InlineData("{}", "any")]
    [InlineData("true", "any")]
    // Extra row: samples/schemas/story-defined.json constrains a typed array with allOf/contains; the type must survive.
    [InlineData("""{"type": "array", "allOf": [{"contains": {"const": 1}}], "items": {"type": "string"}}""", "string[]")]
    public void Literals_type_lists_and_empty_schemas_render(string schema, string expected) =>
        Render(schema).ShouldBe(expected);

    public static TheoryData<string> SampleSchemas()
    {
        var rows = new TheoryData<string>();
        foreach (var file in SampleSchemaFiles())
        {
            rows.Add(Path.GetRelativePath(Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples"), file).Replace('\\', '/'));
        }

        return rows;
    }

    private static IEnumerable<string> SampleSchemaFiles() =>
        Directory.EnumerateFiles(Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples"), "*.json", SearchOption.AllDirectories)
            .Where(f => Path.GetRelativePath(Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples"), f).Split(Path.DirectorySeparatorChar).Contains("schemas"))
            .Order(StringComparer.Ordinal);

    private static (int Minified, int Compact) Sizes(string file)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        return (JsonSerializer.Serialize(document.RootElement).Length, SchemaShape.Render(document.RootElement).Length);
    }

    [Theory]
    [MemberData(nameof(SampleSchemas))]
    public void Sample_schema_shape_is_smaller_than_its_minified_json(string relative)
    {
        var (minified, compact) = Sizes(Path.Combine(Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples"), relative));

        if (minified >= 200)
        {
            compact.ShouldBeLessThan(minified, relative);
        }
    }

    [Fact]
    public void All_sample_shapes_together_are_smaller_than_the_minified_schemas()
    {
        var rows = SampleSchemaFiles().Select(f => (File: Path.GetRelativePath(Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples"), f).Replace('\\', '/'), Size: Sizes(f))).ToList();
        rows.ShouldNotBeEmpty();

        var output = TestContext.Current.TestOutputHelper;
        output?.WriteLine("| file | minified | compact | ratio |");
        output?.WriteLine("|---|---|---|---|");
        foreach (var (file, (minified, compact)) in rows)
        {
            output?.WriteLine($"| {file} | {minified} | {compact} | {(double)compact / minified:0.00} |");
        }

        rows.Sum(r => r.Size.Compact).ShouldBeLessThan(rows.Sum(r => r.Size.Minified));
    }
}
