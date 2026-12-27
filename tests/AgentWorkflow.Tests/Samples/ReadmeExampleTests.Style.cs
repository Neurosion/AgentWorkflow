using System.Text.Json;
using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// README.md example style and rule openings: every json and yaml fence follows the style the README states,
// and each walkthrough step opens with a short plain sentence naming the key that enforces it.
public sealed partial class ReadmeExampleTests
{
    private const int ExpectedOpenings = 6;

    [GeneratedRegex(@"^\s*```(?<lang>[A-Za-z]*)")]
    private static partial Regex Fence();

    [GeneratedRegex(@"^### (?<n>[1-6])\. (?<title>.+)$", RegexOptions.Multiline)]
    private static partial Regex StepHeading();

    [GeneratedRegex(@"(?<=[.!?])\s+(?=[A-Z`])")]
    private static partial Regex SentenceBreak();

    [GeneratedRegex(@"`(?<span>[^`]+)`")]
    private static partial Regex CodeSpan();

    private sealed record Container(char Open, int Members, bool HasChild);

    private sealed class Frame(char open)
    {
        public char Open { get; } = open;
        public int Commas { get; set; }
        public bool Content { get; set; }
        public bool Child { get; set; }
    }

    // Brackets and braces opened and closed on this line, string contents skipped. Anything left open spans lines and is not judged.
    private static (List<Container> Closed, bool SawBrace) Scan(string line, bool yaml)
    {
        var closed = new List<Container>();
        var stack = new Stack<Frame>();
        var sawBrace = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            var quoteStart = (c == '"' || (yaml && c == '\'')) && (!yaml || i == 0 || " [,{:".Contains(line[i - 1]));
            if (quoteStart)
            {
                if (stack.Count > 0) stack.Peek().Content = true;
                i++;
                while (i < line.Length && line[i] != c) i += line[i] == '\\' && c == '"' ? 2 : 1;
                continue;
            }

            if (c is '{' or '[')
            {
                sawBrace |= c == '{';
                if (stack.Count > 0) { stack.Peek().Child = true; stack.Peek().Content = true; }
                stack.Push(new Frame(c));
            }
            else if (c is '}' or ']' && stack.Count > 0)
            {
                var frame = stack.Pop();
                closed.Add(new Container(frame.Open, frame.Content ? frame.Commas + 1 : 0, frame.Child));
            }
            else if (c == ',' && stack.Count > 0) stack.Peek().Commas++;
            else if (!char.IsWhiteSpace(c) && stack.Count > 0) stack.Peek().Content = true;
        }

        return (closed, sawBrace);
    }

    private static IEnumerable<string> LineViolations(string line, bool yaml)
    {
        var text = yaml ? Regex.Replace(line, @"(^|\s)#.*$", "") : Elision().Replace(line, "");
        var (closed, sawBrace) = Scan(text, yaml);
        if (yaml)
        {
            if (sawBrace) yield return "YAML map must be block style, not inline";
            else if (closed.Any(c => c.Open == '[' && c.HasChild)) yield return "YAML list holding maps or lists must be block style";
            yield break;
        }

        if (closed.Any(c => c.Open == '{' && c.Members >= 2)) yield return "JSON object with 2 or more keys must be one key per line";
        if (closed.Any(c => c.Open == '[' && c.HasChild)) yield return "JSON array holding objects or arrays must be one element per line";
    }

    // One message per bad line in every json and yaml fence of the markdown: README.md:<line>: <rule>: <text>.
    // Yaml in the Advanced section is quoted verbatim from the dogfood workflow, so its style is that file's.
    private static IEnumerable<string> StyleViolations(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        string? lang = null;
        var advanced = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var fence = Fence().Match(lines[i]);
            if (fence.Success)
            {
                lang = lang is null ? fence.Groups["lang"].Value : null;
                continue;
            }

            if (lang is null && lines[i].StartsWith("## ", StringComparison.Ordinal)) advanced = lines[i].TrimEnd() == AdvancedHeading;
            if (lang is not ("json" or "yaml") || (advanced && lang == "yaml")) continue;
            foreach (var rule in LineViolations(lines[i], lang == "yaml")) yield return $"README.md:{i + 1}: {rule}: {lines[i].Trim()}";
        }
    }

    private sealed record Step(int Number, string Heading, int HeadingLine, int OpeningLine, string Opening, string Yaml);

    private static List<Step> Steps(string markdown)
    {
        var text = markdown.Replace("\r\n", "\n");
        var lines = text.Split('\n');
        var steps = new List<Step>();
        foreach (Match heading in StepHeading().Matches(text))
        {
            var start = text[..heading.Index].Count(ch => ch == '\n');
            var end = lines.Skip(start + 1).TakeWhile(l => l.Trim() != "---" && !l.StartsWith("### ")).Count() + start + 1;
            var body = lines[(start + 1)..end];
            var first = body.TakeWhile(l => l.Trim().Length == 0).Count();
            var opening = body.Skip(first).TakeWhile(l => l.Trim().Length > 0 && !Fence().IsMatch(l)).ToList();
            var yaml = string.Join("\n", YamlBlock().Matches(string.Join("\n", body)).Select(m => m.Groups["body"].Value));
            steps.Add(new Step(int.Parse(heading.Groups["n"].Value), lines[start].Trim(), start + 1, start + 2 + first, string.Join(" ", opening.Select(l => l.Trim())), yaml));
        }

        return steps;
    }

    private static List<string> Sentences(string opening) =>
        [.. SentenceBreak().Split(opening.Trim()).Where(s => s.Length > 0)];

    // A span names a key of the step YAML: a whole line of it, or a dotted path whose segments are all keys in it.
    private static bool NamesKey(string span, List<YamlLine> yaml)
    {
        if (yaml.Any(l => l.Text == span.Trim())) return true;
        var keys = yaml.Select(l => Regex.Match(l.Text, @"^(?:- )?(?<key>[\w-]+):").Groups["key"].Value).Where(k => k.Length > 0).ToHashSet();
        return Regex.IsMatch(span, @"^[\w-]+(\.[\w-]+)+$") && span.Split('.').All(keys.Contains);
    }

    private static IEnumerable<string> OpeningViolations(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var steps = Steps(markdown);
        for (var n = 1; n <= ExpectedOpenings; n++)
            if (steps.All(s => s.Number != n)) yield return $"README.md: opening {n} is missing ({steps.Count} found, {ExpectedOpenings} expected)";

        for (var i = 0; i < lines.Length; i++)
            if (lines[i].TrimStart().StartsWith("The rule:", StringComparison.Ordinal))
                yield return $"README.md:{i + 1}: rule text starts with \"The rule:\": {lines[i].Trim()}";

        foreach (var step in steps)
        {
            string Where(string rule) => $"README.md:{step.OpeningLine}: opening of \"{step.Heading}\": {rule}";
            var sentences = Sentences(step.Opening);
            if (sentences.Count is < 1 or > 3) yield return Where($"has {sentences.Count} sentences, expected 1 to 3");
            if (Regex.IsMatch(step.Opening, @"\b(e\.g\.|i\.e\.)")) yield return Where("uses an abbreviation the sentence split cannot handle");

            var yaml = YamlLines(step.Yaml);
            var spans = CodeSpan().Matches(step.Opening).Select(m => m.Groups["span"].Value).ToList();
            if (!spans.Any(s => NamesKey(s, yaml))) yield return Where("no enforcing key from the step YAML in a code span");

            var indent = yaml.Count == 0 ? 0 : yaml.Min(l => l.Indent);
            var topKeys = yaml.Where(l => l.Indent == indent).Select(l => l.Text.TrimEnd(':'));
            if (!spans.Any(topKeys.Contains) && !Regex.IsMatch(step.Opening, @"\bevery\b", RegexOptions.IgnoreCase))
                yield return Where("does not say what it applies to (a state code span or \"every\")");
        }
    }

    [Fact]
    public void Every_example_follows_the_stated_style() =>
        StyleViolations(File.ReadAllText(ReadmePath)).ShouldBeEmpty();

    [Fact]
    public void Every_rule_opening_explains_its_enforcing_key()
    {
        var markdown = File.ReadAllText(ReadmePath);
        Steps(markdown).Count.ShouldBe(ExpectedOpenings);
        OpeningViolations(markdown).ShouldBeEmpty();
    }

    [Fact]
    public void The_style_is_stated_once_before_the_first_step()
    {
        var text = File.ReadAllText(ReadmePath).Replace("\r\n", "\n");
        var first = text.IndexOf("### 1. ", StringComparison.Ordinal);
        var intro = text.IndexOf("## End-to-end work item walkthrough", StringComparison.Ordinal);
        foreach (var phrase in new[]
        {
            "JSON objects with 2 or more keys: one key per line",
            "Objects with 0 or 1 key may stay inline",
            "JSON arrays: inline only when every element is a plain scalar",
            "Arrays of objects: one element per line",
            "YAML maps: block style",
            "YAML lists: inline only when every element is a plain scalar",
            "Lists holding maps: block style",
            "`# ...`",
        })
        {
            Regex.Matches(text, Regex.Escape(phrase)).Count.ShouldBe(1, phrase);
            var at = text.IndexOf(phrase, StringComparison.Ordinal);
            at.ShouldBeInRange(intro, first, phrase);
        }
    }

    [Fact]
    public void Every_json_example_parses_after_elision()
    {
        var blocks = JsonBlock().Matches(File.ReadAllText(ReadmePath)).Select(m => m.Groups["body"].Value).ToList();
        blocks.ShouldNotBeEmpty();
        foreach (var block in blocks) Should.NotThrow(() => Shown(block), block);
    }

    private static string Snippet(string lang, string body) => $"```{lang}\n{body}\n```";

    [Theory]
    [InlineData("json", "{ \"item\": \"STORY-1\", \"state\": \"ready\" }", 2, "2 or more keys")]
    [InlineData("json", "{\n  \"output\": { \"outcome\": \"clean\", \"met\": [] }\n}", 3, "2 or more keys")]
    [InlineData("json", "{ \"a\": { \"b\": 1, \"c\": 2 } }", 2, "2 or more keys")]
    [InlineData("json", "[{ \"code\": \"x\" }]", 2, "array holding")]
    [InlineData("json", "[[1, 2]]", 2, "array holding")]
    [InlineData("yaml", "parts: {a: 1}", 2, "YAML map")]
    [InlineData("yaml", "x: [{a: 1}]", 2, "YAML map")]
    [InlineData("yaml", "x: [[a, b]]", 2, "YAML list")]
    [InlineData("yaml", "a:\n  b: 1\n  c: {d: 2}", 4, "YAML map")]
    public void A_badly_styled_example_is_reported_with_its_line(string lang, string body, int line, string rule)
    {
        var violations = StyleViolations(Snippet(lang, body)).ToList();
        violations.ShouldHaveSingleItem().ShouldStartWith($"README.md:{line}: ");
        violations[0].ShouldContain(rule);
    }

    [Fact]
    public void A_fence_outside_the_walkthrough_is_scanned_too()
    {
        var markdown = "# Title\n\n## Example requests\n\n```json\n{ \"a\": 1, \"b\": 2 }\n```\n\n## Other\n\n```yaml\nx: {a: 1}\n```";
        StyleViolations(markdown).Select(v => v[..v.IndexOf(": ", StringComparison.Ordinal)]).ShouldBe(["README.md:6", "README.md:12"]);
    }

    [Fact]
    public void Only_yaml_inside_the_advanced_section_is_exempt_from_the_style()
    {
        var fence = "```yaml\nx: {a: 1}\n```";
        var markdown = $"## How it works\n{fence}\n{AdvancedHeading}\n{fence}\n## Other checks\n{fence}";
        StyleViolations(markdown).Select(v => v[..v.IndexOf(": ", StringComparison.Ordinal)]).ShouldBe(["README.md:3", "README.md:11"]);
    }

    [Fact]
    public void A_json_fence_inside_the_advanced_section_is_still_scanned() =>
        StyleViolations($"{AdvancedHeading}\n{Snippet("json", "{ \"a\": 1, \"b\": 2 }")}").ShouldHaveSingleItem().ShouldStartWith("README.md:3: ");

    [Fact]
    public void A_fence_of_another_language_is_not_scanned() =>
        StyleViolations(Snippet("sh", "echo { \"a\": 1, \"b\": 2 }")).ShouldBeEmpty();

    [Theory]
    [InlineData("json", "{}")]
    [InlineData("json", "{ \"code\": \"no-ready-task\" }")]
    [InlineData("json", "[]")]
    [InlineData("json", "[\"AC1\", \"AC2\"]")]
    [InlineData("json", "\"required\": [\"description\", \"criteria\"]")]
    [InlineData("json", "{ \"a\": 1, ... }")]
    [InlineData("json", "{\n  \"a\": 1,\n  ...\n}")]
    [InlineData("json", "{ \"message\": \"use {a, b}, then [c]\" }")]
    [InlineData("json", "{ \"m\": \"x\\\", y\" }")]
    [InlineData("json", "{\n  \"a\": 1,\n  \"b\": 2\n}")]
    [InlineData("yaml", "parts: [description, criteria]")]
    [InlineData("yaml", "before: [lint, build, run-tests]")]
    [InlineData("yaml", "# ...")]
    [InlineData("yaml", "lease: PT2H   # see {x}")]
    [InlineData("yaml", "msg: \"{x}\"")]
    public void A_well_styled_example_is_not_reported(string lang, string body) =>
        StyleViolations(Snippet(lang, body)).ShouldBeEmpty();

    // Six steps, each a heading, an opening, a yaml fence and a divider; the opening and YAML of step 3 can be replaced.
    private static string Steps6(string opening3, string? yaml3 = null, int? without = null, string? extra = null)
    {
        string Step(int n) => $"### {n}. Title {n}\n\n"
            + (n == 3 ? opening3 : $"Every step {n} is checked. `key{n}: v` makes the server refuse it.") + "\n\n"
            + $"```yaml\n{(n == 3 && yaml3 is not null ? yaml3 : $"s{n}:\n  key{n}: v\n  output:\n    schema: x")}\n```\n\n---\n\n";
        return "## Walkthrough\n\n" + (extra ?? "") + string.Concat(Enumerable.Range(1, 6).Where(n => n != without).Select(Step));
    }

    private const string GoodOpening = "Every claim holds the item. `key3: v` makes the server refuse a second claim.";

    [Fact]
    public void A_well_formed_set_of_openings_passes() =>
        OpeningViolations(Steps6(GoodOpening)).ShouldBeEmpty();

    [Fact]
    public void A_missing_step_heading_is_reported()
    {
        var violations = OpeningViolations(Steps6(GoodOpening, without: 3)).ToList();
        violations.ShouldHaveSingleItem().ShouldContain("opening 3 is missing (5 found, 6 expected)");
    }

    [Fact]
    public void An_opening_that_starts_with_the_rule_is_reported_with_heading_and_line()
    {
        var markdown = Steps6("The rule: only a reviewer can approve. Every claim. `key3: v` is it.");
        var line = markdown.Split('\n').ToList().FindIndex(l => l.StartsWith("The rule:")) + 1;
        var violations = OpeningViolations(markdown).ToList();
        violations.ShouldContain(v => v.StartsWith($"README.md:{line}: ") && v.Contains("The rule:"));
    }

    [Fact]
    public void The_rule_prefix_elsewhere_in_the_walkthrough_is_reported()
    {
        var markdown = Steps6(GoodOpening, extra: "The rule: a stray line.\n\n");
        OpeningViolations(markdown).ShouldHaveSingleItem().ShouldStartWith("README.md:3: ");
    }

    [Fact]
    public void An_opening_reports_its_heading_and_line()
    {
        var markdown = Steps6("Every claim holds the item.");
        var line = markdown.Split('\n').ToList().IndexOf("Every claim holds the item.") + 1;
        var violation = OpeningViolations(markdown).ShouldHaveSingleItem();
        violation.ShouldStartWith($"README.md:{line}: ");
        violation.ShouldContain("### 3. Title 3");
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("One sentence only.", 1)]
    [InlineData("One. Two. Three.", 3)]
    [InlineData("One. Two. Three. Four.", 4)]
    [InlineData("Every a. `x: y` on b.", 2)]
    public void Sentences_are_counted_by_their_end_marks(string opening, int count) =>
        Sentences(opening).Count.ShouldBe(count);

    [Theory]
    [InlineData("Every claim holds the item. `key3: v` is set. It refuses. It also saves.")]
    [InlineData("")]
    public void An_opening_with_no_sentences_or_four_is_reported(string opening) =>
        OpeningViolations(Steps6(opening)).ShouldContain(v => v.Contains("expected 1 to 3"));

    [Theory]
    [InlineData("Every claim holds the item. `key3: v` makes it so.", true)]
    [InlineData("Every claim holds the item in plain words.", false)]
    [InlineData("Every claim holds the item. `roles: [reviewer]` makes it so.", false)]
    [InlineData("Every claim holds the item. `output.schema` makes it so.", true)]
    [InlineData("Every claim holds the item. `output.bogus` makes it so.", false)]
    [InlineData("Every claim holds the item. `output.review.covers: criteria` makes it so.", false)]
    [InlineData("Every claim holds the item. `2 hours` makes it so.", false)]
    public void An_opening_must_cite_a_key_of_its_own_step_yaml(string opening, bool passes)
    {
        var violations = OpeningViolations(Steps6(opening, yaml3: "s3:\n  key3: v\n  output:\n    schema: x")).ToList();
        if (passes) violations.ShouldBeEmpty();
        else violations.ShouldHaveSingleItem().ShouldContain("no enforcing key");
    }

    [Theory]
    [InlineData("Every claim holds the item. `lease: PT2H` makes it so.", "claim:\n  lease: PT2H   # 2 hours", true)]
    [InlineData("Every claim holds the item. `2 hours` makes it so.", "claim:\n  lease: PT2H   # 2 hours", false)]
    public void A_yaml_comment_is_not_part_of_the_key(string opening, string yaml, bool passes)
    {
        var violations = OpeningViolations(Steps6(opening, yaml)).ToList();
        if (passes) violations.ShouldBeEmpty();
        else violations.ShouldHaveSingleItem().ShouldContain("no enforcing key");
    }

    [Theory]
    [InlineData("Plain claims hold things. `key3: v` is set.", false)]
    [InlineData("A claim in `s3` holds things. `key3: v` is set.", true)]
    [InlineData("Every claim holds things. `key3: v` is set.", true)]
    public void An_opening_must_say_what_it_applies_to(string opening, bool passes)
    {
        var violations = OpeningViolations(Steps6(opening)).ToList();
        if (passes) violations.ShouldBeEmpty();
        else violations.ShouldHaveSingleItem().ShouldContain("applies to");
    }
}
