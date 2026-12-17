using System.Text.RegularExpressions;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Mcp.Reading;
using Shouldly;

namespace AgentWorkflow.Tests.Docs;

// The tool reference lists every selectable reply part of each tool and marks its defaults; plugin copies match the source docs.
public partial class ReplyPartsDocsTests
{
    private const string ToolReference = "docs/tool-reference.md";

    private static string Read(string path) => File.ReadAllText(Path.Combine(SourceTree.Root, path));

    [GeneratedRegex(@"^\| `(?<part>[^`]+)` \| (?<keys>[^|]+) \| (?<default>yes|no) \|\s*$", RegexOptions.Multiline)]
    private static partial Regex Row();

    private static string Section(string text, string tool)
    {
        var start = text.IndexOf($"### `{tool}` reply parts", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0, $"no reply parts section for {tool}");
        var end = text.IndexOf("\n#", start + 1, StringComparison.Ordinal);
        var section = end < 0 ? text[start..] : text[start..end];
        return section;
    }

    public static TheoryData<string> Tools() => new(
        ReplyShapes.ClaimNext.Tool, ReplyShapes.GetItem.Tool, ReplyShapes.Submit.Tool, ReplyShapes.CreateItem.Tool);

    private static ReplyShape Shape(string tool) =>
        new[] { ReplyShapes.ClaimNext, ReplyShapes.GetItem, ReplyShapes.Submit, ReplyShapes.CreateItem }.Single(s => s.Tool == tool);

    [Theory]
    [MemberData(nameof(Tools))]
    public void The_reply_table_lists_every_selectable_part_and_marks_exactly_the_defaults(string tool)
    {
        var shape = Shape(tool);
        var section = Section(Read(ToolReference), tool);

        var rows = Row().Matches(section).ToDictionary(m => m.Groups["part"].Value, m => (Keys: m.Groups["keys"].Value.Trim(), Default: m.Groups["default"].Value == "yes"));

        rows.Keys.ToArray().ShouldBe(shape.Selectable.Keys.ToArray());
        foreach (var (part, keys) in shape.Selectable)
        {
            rows[part].Keys.ShouldBe(string.Join(", ", keys.Select(k => $"`{k}`")));
            rows[part].Default.ShouldBe(shape.Defaults.Contains(part));
        }
    }

    [Fact]
    public void The_reply_table_names_the_always_sent_keys()
    {
        var text = Read(ToolReference);
        foreach (var shape in new[] { ReplyShapes.ClaimNext, ReplyShapes.GetItem, ReplyShapes.Submit, ReplyShapes.CreateItem })
        {
            var always = Section(text, shape.Tool).Split('\n').First(l => l.StartsWith("Always:", StringComparison.Ordinal));
            foreach (var key in shape.Always)
            {
                always.ShouldContain($"`{key}`");
            }
        }
    }

    [Fact]
    public void Create_item_says_it_has_no_selectable_parts()
    {
        Section(Read(ToolReference), ReplyShapes.CreateItem.Tool).ShouldContain("No selectable parts");
    }

    private const string AfterArgumentChecks = "after the general argument checks";

    private const string BeforeToolLogic = "before any refusal from the tool's own logic";

    private const string TooBroad = "wins over any other refusal";

    // TC28
    [Theory]
    [InlineData("docs/tool-reference.md")]
    [InlineData("samples/claude-code/plugin/docs/tool-reference.md")]
    public void An_unknown_include_is_documented_after_the_argument_checks_and_before_the_tools_own_refusals(string path)
    {
        var text = Read(path);
        text.ShouldContain(BeforeToolLogic);
        text.ShouldContain(AfterArgumentChecks);
        text.ShouldContain("`invalid-argument`, target `include`");
        text.ShouldNotContain(TooBroad);
    }

    // TC29
    [Theory]
    [InlineData("docs/agents/workflow-loop.md")]
    [InlineData("samples/claude-code/plugin/docs/agents/workflow-loop.md")]
    public void The_workflow_loop_orders_an_unknown_include_the_same_way(string path)
    {
        var text = Read(path);
        text.ShouldContain(BeforeToolLogic);
        text.ShouldContain(AfterArgumentChecks);
        text.ShouldNotContain(TooBroad);
    }

    // TC30
    [Fact]
    public async Task The_documented_order_is_the_behavior_argument_errors_first_then_include_then_not_found()
    {
        await using var server = await TestServer.StartAsync("dev");
        var bogus = new[] { "bogus" };

        var missing = await server.CallAsync(ToolNames.GetItem, new() { ["include"] = bogus });
        var unknownItem = await server.CallAsync(ToolNames.GetItem, new() { ["item"] = "NOPE-1", ["include"] = bogus });

        var missingViolation = TestServer.Json(missing).GetProperty("violations").EnumerateArray().ShouldHaveSingleItem();
        missingViolation.GetProperty("code").GetString().ShouldBe("invalid-argument");
        missingViolation.GetProperty("target").GetString().ShouldBe("item");
        var includeViolation = TestServer.Json(unknownItem).GetProperty("violations").EnumerateArray().ShouldHaveSingleItem();
        includeViolation.GetProperty("code").GetString().ShouldBe("invalid-argument");
        includeViolation.GetProperty("target").GetString().ShouldBe("include");
    }

    [Theory]
    [InlineData("tool-reference.md")]
    [InlineData("user-guide.md")]
    [InlineData("getting-started.md")]
    [InlineData("agents/workflow-loop.md")]
    public void Plugin_copies_equal_the_source_docs(string doc)
    {
        Read($"samples/claude-code/plugin/docs/{doc}").ShouldBe(Read($"docs/{doc}"));
    }

    [Theory]
    [InlineData("docs/agents/workflow-loop.md")]
    [InlineData("docs/tool-reference.md")]
    public void Agents_are_told_to_pass_include_moves_for_a_submit_shape(string path)
    {
        Read(path).ShouldContain("include: [\"moves\"]");
    }
}
