using System.Text.RegularExpressions;
using AgentWorkflow.Cli;
using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Tests.Architecture;
using Shouldly;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Tests.Samples;

// Each step of build-a-workflow ends in a whole file a newcomer can copy; every one loads as the server loads it.
public sealed partial class BuildAWorkflowStepsTests : IDisposable
{
    private const string Doc = "docs/build-a-workflow.md";
    private const string AnswerSchema = "schemas/answer.json";

    private readonly string _temp = Directory.CreateTempSubdirectory("aw-build-steps").FullName;

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    public static TheoryData<int> Steps() => [.. Sections().Keys];

    [Theory]
    [MemberData(nameof(Steps))]
    public async Task Whole_file_after_each_step_passes_validate_workflow(int step)
    {
        var (exit, stdout, stderr) = await Validate(WholeFile(step), step);

        exit.ShouldBe(0, $"step {step}: {stdout}{stderr}");
        stdout.ShouldStartWith("OK");
    }

    [Fact]
    public void Every_step_has_one_whole_file_block()
    {
        var text = Read();
        var headings = Headings().Matches(text).Select(m => int.Parse(m.Groups["n"].Value)).ToList();
        var sections = Sections();

        headings.ShouldBe([.. Enumerable.Range(1, headings.Count)]);
        sections.Keys.ShouldBe(headings);
        foreach (var (step, section) in sections)
        {
            Details().Matches(section).Count.ShouldBe(1, $"step {step}");
            Details().Match(section).Groups["n"].Value.ShouldBe(step.ToString());
            Fences(Details().Match(section).Value, "yaml").Count.ShouldBe(1, $"step {step}");
        }
    }

    [Fact]
    public async Task Broken_step_file_fails_validation()
    {
        var broken = WholeFile(1).Replace("            roles: dev\n", "", StringComparison.Ordinal);

        var (exit, _, stderr) = await Validate(broken, 1);

        exit.ShouldBe(1);
        stderr.ShouldContain("roles");
    }

    [Fact]
    public void Step_6_declares_the_parking_state_and_decision_type_outside_comments()
    {
        var problems = ParkingProblems(WholeFile(6));

        problems.ShouldBeEmpty();
    }

    [Fact]
    public void Commented_decision_type_fails_the_step_6_check()
    {
        var text = WholeFile(6);
        var at = text.IndexOf("  decision:\n", StringComparison.Ordinal);
        var commented = text[..at] + string.Join('\n', text[at..].Split('\n').Select(l => l.Length == 0 ? l : "# " + l));

        var problems = ParkingProblems(commented);

        problems.ShouldBe(["decision type missing"]);
    }

    [Fact]
    public void Details_blocks_render_as_code_and_whole_files_use_block_maps()
    {
        foreach (var (step, section) in Sections())
        {
            var details = Details().Match(section).Value;
            details.ShouldContain("</summary>\n\n```yaml\n", customMessage: $"step {step}");
            details.ShouldContain("\n```\n\n</details>", customMessage: $"step {step}");

            var flowMaps = WholeFile(step).Split('\n').Select(l => QuotedOrComment().Replace(l, ""))
                .Where(l => FlowMap().IsMatch(l)).ToList();
            flowMaps.ShouldBeEmpty($"step {step}");
        }
    }

    [Fact]
    public void Guide_contrasts_with_and_inputs()
    {
        var text = Read();
        var at = text.IndexOf("### `with:` and `inputs:`", StringComparison.Ordinal);
        at.ShouldBeGreaterThan(0);
        var section = text[at..];
        section = section[..(section.IndexOf("\n## ", StringComparison.Ordinal) is var end and > 0 ? end : section.Length)];

        section.ShouldContain("`with:`");
        section.ShouldContain("`inputs:`");
        section.ShouldContain("`before`");
        section.ShouldContain("`after`");
        section.ShouldContain("link");
        section.ShouldContain("Why:");
    }

    // The stated rule: `with:` placeholders load for a catalog command; `inputs:` values stay literal.
    [Fact]
    public async Task Stated_with_inputs_rule_matches_the_loader()
    {
        var whole = WholeFile(8);
        var inputsPlaceholder = whole.Replace("link: depends-on", "link: \"{branch}\"", StringComparison.Ordinal);
        var withPlaceholder = whole.Replace("ref: \"{branch}\"", "ref: \"{branch}\"\n                  message: \"{nope}\"", StringComparison.Ordinal);

        var (okExit, okOut, _) = await Validate(whole, 8);
        var (inputsExit, _, inputsErr) = await Validate(inputsPlaceholder, 8);
        var (withExit, _, withErr) = await Validate(withPlaceholder, 8);

        okExit.ShouldBe(0, okOut);
        inputsExit.ShouldBe(1);
        inputsErr.ShouldContain("no link kind '{branch}'");
        withExit.ShouldBe(1);
        withErr.ShouldContain("unknown placeholder '{nope}'");
    }

    [Theory]
    [MemberData(nameof(Steps))]
    public void Step_prose_names_only_what_its_whole_file_shows(int step)
    {
        var missing = MissingSpans(Prose(Sections()[step]), WholeFile(step));

        missing.ShouldBeEmpty($"step {step}");
    }

    [Fact]
    public void Span_match_is_whole_token()
    {
        MissingSpans("An `ask` here", "task:").ShouldBe(["ask"]);
        MissingSpans("A `lease` here", "lease-release").ShouldBe(["lease"]);
        MissingSpans("A `foo-bar` here", "foo").ShouldBe(["foo-bar"]);
        MissingSpans("A `lease-release` and `ask`", "do: [lease-release]\nask:").ShouldBeEmpty();
    }

    // Step text outside fences and outside the <details> block.
    private static string Prose(string section)
    {
        var noDetails = Details().Replace(section, "");
        var noFences = Fence().Replace(noDetails, "");

        return noFences;
    }

    private static List<string> MissingSpans(string prose, string file)
    {
        var missing = CodeSpan().Matches(prose).Select(m => m.Groups[1].Value)
            .Where(span => Word().IsMatch(span))
            .Where(span => !Regex.IsMatch(file, "(?<![a-z0-9-])" + Regex.Escape(span) + "(?![a-z0-9-])"))
            .Distinct()
            .ToList();

        return missing;
    }

    // Problems with the parking shape; comments drop out because the text is parsed.
    private static List<string> ParkingProblems(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        var root = (YamlMappingNode)stream.Documents[0].RootNode;
        var types = (YamlMappingNode)root["types"];
        var problems = new List<string>();

        var story = (YamlMappingNode)types["story"];
        var states = (YamlMappingNode)story["states"];
        var parked = Child(states, "awaiting-decision");
        if (parked is null || Child((YamlMappingNode?)Child((YamlMappingNode)parked, "actions") ?? new YamlMappingNode(), "resume") is null && !HasKey(parked, "actions", "resume"))
        {
            problems.Add("awaiting-decision with resume missing");
        }

        var ask = (YamlMappingNode)((YamlMappingNode)root["actions"])["ask"];
        ((YamlScalarNode)ask["to"]).Value.ShouldBe("awaiting-decision");
        var claimable = states.Children.Values.OfType<YamlMappingNode>().Any(s => HasKey(s, "actions", "ask"));
        if (!claimable)
        {
            problems.Add("ask on a state missing");
        }

        if (!types.Children.ContainsKey("decision"))
        {
            problems.Add("decision type missing");
            return problems;
        }

        var decision = (YamlMappingNode)types["decision"];
        var answer = (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)((YamlMappingNode)decision["states"])["open"])["actions"])["answer"];
        var target = ((YamlScalarNode)answer["to"]).Value!;
        var answered = (YamlMappingNode)((YamlMappingNode)decision["states"])[target];
        ((YamlScalarNode)answer["roles"]).Value.ShouldBe("human");
        if (((YamlScalarNode?)Child(answered, "satisfies-dependencies"))?.Value != "true")
        {
            problems.Add("answered state does not satisfy dependencies");
        }

        return problems;
    }

    private static YamlNode? Child(YamlMappingNode map, string key) => map.Children.TryGetValue(key, out var node) ? node : null;

    private static bool HasKey(YamlNode node, string first, string second) =>
        node is YamlMappingNode map && Child(map, first) is YamlMappingNode inner && inner.Children.ContainsKey(second);

    private async Task<(int Exit, string Out, string Err)> Validate(string yaml, int step)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_temp, $"step{step}-{Guid.NewGuid():N}")).FullName;
        var file = Path.Combine(dir, "my.workflow.yaml");
        File.WriteAllText(file, yaml);
        // The schema file saved at step 6 stays beside the file for every later step.
        var schemas = Sections().Where(kv => kv.Key <= step).SelectMany(kv => Fences(Details().Match(kv.Value).Value, "json")).ToList();
        if (schemas.SingleOrDefault() is { } schema)
        {
            Directory.CreateDirectory(Path.Combine(dir, "schemas"));
            File.WriteAllText(Path.Combine(dir, AnswerSchema), schema);
        }

        string[] args = ["--file", file, "--commands", Path.Combine(SourceTree.Root, "samples", "commands.yaml"), "--repo-root", SourceTree.Root];
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await ValidateWorkflowCommand.RunAsync(() => ValidateHost.CreateBuilder(args).Build(), stdout, stderr);

        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static string WholeFile(int step) => Fences(Details().Match(Sections()[step]).Value, "yaml").Single();

    private static List<string> Fences(string text, string lang) =>
        [.. Fence().Matches(text).Where(m => m.Groups["lang"].Value == lang).Select(m => m.Groups["body"].Value)];

    private static SortedDictionary<int, string> Sections()
    {
        var text = Read();
        var heads = Headings().Matches(text).ToList();
        var end = text.IndexOf("\n## ", heads[^1].Index, StringComparison.Ordinal);
        var result = new SortedDictionary<int, string>();
        for (var i = 0; i < heads.Count; i++)
        {
            var to = i + 1 < heads.Count ? heads[i + 1].Index : end;
            result[int.Parse(heads[i].Groups["n"].Value)] = text[heads[i].Index..to];
        }

        return result;
    }

    private static string Read() => File.ReadAllText(Path.Combine(SourceTree.Root, Doc)).ReplaceLineEndings("\n");

    [GeneratedRegex(@"^### (?<n>\d+)\. ", RegexOptions.Multiline)]
    private static partial Regex Headings();

    [GeneratedRegex(@"<details>\n<summary>Whole file after step (?<n>\d+)</summary>.*?</details>", RegexOptions.Singleline)]
    private static partial Regex Details();

    [GeneratedRegex(@"```(?<lang>\w*)\n(?<body>.*?)```", RegexOptions.Singleline)]
    private static partial Regex Fence();

    [GeneratedRegex("\"[^\"]*\"|\\s#.*$")]
    private static partial Regex QuotedOrComment();

    [GeneratedRegex("`([^`\n]+)`")]
    private static partial Regex CodeSpan();

    [GeneratedRegex("^[a-z][a-z0-9-]*$")]
    private static partial Regex Word();

    [GeneratedRegex(@"[{}]")]
    private static partial Regex FlowMap();
}
