using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Mcp.Reading;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// README.md "How it works" is run: its story replays against an in-process server on samples/readme.workflow.yaml,
// and every call and reply the README shows must match what the server returns.
public sealed partial class ReadmeExampleTests : IDisposable
{
    private static readonly string ReadmePath = Path.Combine(SourceTree.Root, "README.md");
    private static readonly string Workflow = Path.Combine(SourceTree.Root, "samples", "readme.workflow.yaml");
    private static readonly string DogfoodWorkflow = Path.Combine(SourceTree.Root, "samples", "agentworkflow.dogfood.workflow.yaml");

    // Its yaml quotes the dogfood workflow, so the story replay and the readme workflow checks leave it out.
    private const string AdvancedHeading = "## Advanced: how this repo builds itself";

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-readme").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [GeneratedRegex(@"^(?:The )?(?<role>[A-Za-z0-9-]+) calls `(?<tool>[a-z_]+)`:\s*```json\r?\n(?<args>.*?)```(\s*(?:The server (?<kind>replies|refuses):|<details>\s*<summary>The server (?<kind>replies|refuses)</summary>)\s*```json\r?\n(?<reply>.*?)```)?", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex Call();

    [GeneratedRegex(@"```json\r?\n(?<body>.*?)```", RegexOptions.Singleline)]
    private static partial Regex JsonBlock();

    [GeneratedRegex(@",?\s*\.\.\.\s*(?=[}\]])")]
    private static partial Regex Elision();

    private sealed record DocCall(string Role, string Tool, string Args, string? Reply, bool Refused);

    private static string Section()
    {
        var text = File.ReadAllText(ReadmePath);
        var start = text.IndexOf("## How it works", StringComparison.Ordinal);
        var end = text.IndexOf("## Quick start", StringComparison.Ordinal);
        (start >= 0 && end > start).ShouldBeTrue("README sections moved");
        var story = text[start..end];
        var advanced = AdvancedSection(story);
        return advanced.Length == 0 ? story : story.Replace(advanced, "");
    }

    // From the Advanced heading to the next second-level heading; empty when there is no such section.
    private static string AdvancedSection(string markdown)
    {
        var start = markdown.IndexOf(AdvancedHeading, StringComparison.Ordinal);
        if (start < 0) return "";
        var end = markdown.IndexOf("\n## Other checks", start, StringComparison.Ordinal);
        return end < 0 ? markdown[start..] : markdown[start..(end + 1)];
    }

    private static List<DocCall> Calls(string section) =>
        [.. Call().Matches(section).Select(m => new DocCall(m.Groups["role"].Value, m.Groups["tool"].Value, m.Groups["args"].Value,
            m.Groups["reply"].Success ? m.Groups["reply"].Value : null, m.Groups["kind"].Value == "refuses"))];

    private static DocCall Doc(List<DocCall> calls, string role, string tool, string contains) =>
        calls.Where(c => c.Role == role && c.Tool == tool && c.Args.Contains(contains)).ToList().ShouldHaveSingleItem($"README shows one '{role}' '{tool}' call containing {contains}");

    private static string Block(string section, string contains) =>
        JsonBlock().Matches(section).Select(m => m.Groups["body"].Value).Where(b => b.Contains(contains)).ToList().ShouldHaveSingleItem($"README shows one json block containing {contains}");

    private static JsonElement Shown(string reply) => JsonDocument.Parse(Elision().Replace(reply, "")).RootElement;

    // Every member the README shows must equal the server's; the server may carry more.
    private static void Contains(JsonElement shown, JsonElement actual, string path, string where)
    {
        switch (shown.ValueKind)
        {
            case JsonValueKind.Object:
                actual.ValueKind.ShouldBe(JsonValueKind.Object, $"{where}: {path} is not an object in {actual.GetRawText()}");
                foreach (var member in shown.EnumerateObject())
                {
                    actual.TryGetProperty(member.Name, out var value).ShouldBeTrue($"{where}: reply has no {path}/{member.Name}: {actual.GetRawText()}");
                    Contains(member.Value, value, path + "/" + member.Name, where);
                }

                break;
            case JsonValueKind.Array:
                actual.ValueKind.ShouldBe(JsonValueKind.Array, $"{where}: {path} is not an array in {actual.GetRawText()}");
                actual.GetArrayLength().ShouldBeGreaterThanOrEqualTo(shown.GetArrayLength(), $"{where}: {path} has fewer items: {actual.GetRawText()}");
                for (var i = 0; i < shown.GetArrayLength(); i++) Contains(shown[i], actual[i], $"{path}[{i}]", where);
                break;
            default:
                if (shown.ValueKind == JsonValueKind.String && shown.GetString() == "...") return;
                if (shown.ValueKind == JsonValueKind.String) actual.GetString().ShouldBe(shown.GetString(), $"{where}: {path}");
                else actual.GetRawText().ShouldBe(shown.GetRawText(), $"{where}: {path}");
                break;
        }
    }

    // samples/commands.yaml is not used: its lint, build and run-tests run dotnet format, build and test in a real worktree, which a
    // temp directory is not. Here each is one harmless dotnet call; the failing catalog makes run-tests exit non-zero.
    private string Catalog(bool testsFail)
    {
        string Command(string name, string args) => $$"""
              {{name}}:
                executable: {name: dotnet, args: [{{args}}]}
                timeout: 2m
                env: [PATH, HOME, USERPROFILE, APPDATA, LOCALAPPDATA, TEMP, TMP, SystemRoot, ProgramFiles, "ProgramFiles(x86)", ProgramData, DOTNET_ROOT]
            """;
        var text = "commands:\n" + Command("lint", "--version") + "\n" + Command("build", "--version") + "\n"
            + Command("run-tests", testsFail ? "no-such-dotnet-command-for-readme-test" : "--version") + "\n";
        var path = Path.Combine(_dir, testsFail ? "failing-commands.yaml" : "commands.yaml");
        File.WriteAllText(path, text);
        return path;
    }

    private Dictionary<string, string?> Config(string store, bool testsFail)
    {
        var config = TestServer.Config(Workflow);
        config["Store:File:Root"] = store;
        config["Commands:Path"] = Catalog(testsFail);
        return config;
    }

    private static Dictionary<string, object?> Args(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!.ToDictionary(p => p.Key, p => (object?)p.Value);

    private static async Task<(JsonElement Json, bool IsError)> Call(TestServer server, string tool, string argsJson)
    {
        var result = await server.CallAsync(tool, Args(argsJson));
        return (TestServer.Json(result), result.IsError == true);
    }

    private static async Task<JsonElement> Replay(TestServer server, DocCall doc, string id)
    {
        var where = $"README {doc.Role} {doc.Tool} {doc.Args.Trim()}";
        var (json, isError) = await Call(server, doc.Tool, doc.Args);
        isError.ShouldBe(doc.Refused, $"{where}: {json.GetRawText()}");
        if (doc.Reply is not null) Contains(Shown(doc.Reply), json, "", where + " => " + json.GetRawText());
        return json;
    }

    [GeneratedRegex(@"```yaml\r?\n(?<body>.*?)```", RegexOptions.Singleline)]
    private static partial Regex YamlBlock();

    private sealed record YamlLine(int Indent, string Text);

    // Comments and blank lines dropped; indentation kept. A `# ...` comment line (or `...` in a sample) marks lines the excerpt skips.
    private static List<YamlLine> YamlLines(string text) =>
        [.. text.Replace("\r\n", "\n").Split('\n')
            .Select(l => l.Trim() == "# ..." ? l.Replace("# ...", "...") : Regex.Replace(l, @"(^|\s)#.*$", "").TrimEnd())
            .Where(l => l.Trim().Length > 0)
            .Select(l => new YamlLine(l.Length - l.TrimStart().Length, l.Trim()))];

    // Each run of excerpt lines between `...` markers is a contiguous run of the sample, and every line keeps its nesting
    // relative to the excerpt's first line.
    private static bool IsExcerptOf(string excerpt, string sample)
    {
        var lines = YamlLines(excerpt);
        var segments = new List<List<YamlLine>> { new() };
        foreach (var line in lines)
        {
            if (line.Text == "...") segments.Add([]);
            else segments[^1].Add(line);
        }

        var source = YamlLines(sample);
        var docBase = segments.First(s => s.Count > 0)[0].Indent;
        var sampleBase = -1;
        var position = 0;
        foreach (var segment in segments.Where(g => g.Count > 0))
        {
            var found = -1;
            for (var j = position; j + segment.Count <= source.Count && found < 0; j++)
            {
                var origin = sampleBase < 0 ? source[j].Indent : sampleBase;
                var offset = sampleBase < 0 ? segment[0].Indent : docBase;
                if (segment.Select((line, i) => source[j + i].Text == line.Text && source[j + i].Indent - origin == line.Indent - offset).All(ok => ok)) found = j;
            }

            if (found < 0) return false;
            if (sampleBase < 0) sampleBase = source[found].Indent;
            position = found + segment.Count;
        }

        return true;
    }

    [Fact]
    public void Every_yaml_excerpt_is_taken_from_the_sample_workflow()
    {
        var sample = File.ReadAllText(Workflow);
        var blocks = YamlBlock().Matches(Section()).Select(m => m.Groups["body"].Value).ToList();
        blocks.Count.ShouldBeGreaterThan(0);
        foreach (var block in blocks) IsExcerptOf(block, sample).ShouldBeTrue($"README yaml is not an excerpt of samples/readme.workflow.yaml:\n{block}");
    }

    [Fact]
    public void Advanced_section_yaml_is_excerpt_of_the_dogfood_workflow()
    {
        var sample = File.ReadAllText(DogfoodWorkflow);
        var section = AdvancedSection(File.ReadAllText(ReadmePath));
        var blocks = YamlBlock().Matches(section).Select(m => m.Groups["body"].Value).ToList();
        blocks.Count.ShouldBe(2);
        foreach (var block in blocks) IsExcerptOf(block, sample).ShouldBeTrue($"README yaml is not an excerpt of samples/agentworkflow.dogfood.workflow.yaml:\n{block}");
    }

    [Theory]
    [InlineData("actions:\n  claim:\n  lease: PT2H")]
    [InlineData("actions:\n  claim:\n      lease: PT2H")]
    [InlineData("ready:\n  context:\n    parts: [description]")]
    [InlineData("ready:\n  actions:\n    submitted:\n      to: in-review")]
    public void A_misnested_or_altered_excerpt_is_refused(string excerpt) =>
        IsExcerptOf(excerpt, File.ReadAllText(Workflow)).ShouldBeFalse();

    // The schema excerpt shows what the file requires; the file may say more (patterns, descriptions).
    [Fact]
    public void The_schema_excerpt_matches_the_defined_schema()
    {
        var excerpt = Block(Section(), "\"required\": [\"description\", \"criteria\"]");
        var file = File.ReadAllText(Path.Combine(SourceTree.Root, "samples", "schemas", "readme.story-defined.json"));
        Contains(Shown(excerpt), JsonDocument.Parse(file).RootElement, "", "README schema excerpt");
    }

    // The servers a call may use, by the role name the README gives.
    private static string ServerFor(DocCall call) => call.Role switch
    {
        "dev" => call.Reply?.Contains("command-failed") == true ? "dev-1-failing" : "dev-1",
        "Anyone" => "dev-2",
        var role => role,
    };

    // What a refused call must leave alone: the item and its history.
    private static async Task<string> Snapshot(TestServer server)
    {
        var item = await Call(server, "get_item", """{ "item": "STORY-1" }""");
        var history = await Call(server, "get_item", """{ "item": "STORY-1", "include": ["history"] }""");
        return item.Json.GetRawText() + (history.Json.TryGetProperty("history", out var moves) ? moves.GetRawText() : "");
    }

    [Fact]
    public async Task The_story_replays_as_the_README_shows_it()
    {
        var section = Section();
        var calls = Calls(section);
        calls.Count.ShouldBe(14, "the README story shows 14 calls; update the test with it");
        // Every reply label is consumed by a call, so a label the parser misses fails here instead of going unchecked.
        Regex.Matches(section, @"^The server (replies|refuses):|<summary>The server (replies|refuses)</summary>", RegexOptions.Multiline).Count.ShouldBe(calls.Count, "every README call shows its reply");
        calls.ShouldAllBe(c => c.Reply != null, "every README call's reply is compared");

        var store = Directory.CreateDirectory(Path.Combine(_dir, "items")).FullName;
        var good = Config(store, testsFail: false);
        var servers = new Dictionary<string, TestServer>();
        try
        {
            servers["analyst"] = await TestServer.StartAsync("analyst", "analyst-1", config: good);
            servers["dev-1"] = await TestServer.StartAsync("dev", "dev-1", config: good);
            servers["dev-2"] = await TestServer.StartAsync("dev", "dev-2", config: good);
            servers["reviewer"] = await TestServer.StartAsync("reviewer", "reviewer-1", config: good);
            servers["dev-1-failing"] = await TestServer.StartAsync("dev", "dev-1", config: Config(store, testsFail: true));

            var seen = new List<string>();
            JsonElement? history = null;
            foreach (var doc in calls)
            {
                var server = servers[ServerFor(doc)];
                var created = seen.Contains("create_item");
                var before = created ? await Snapshot(servers["dev-2"]) : null;

                // A field the schema does not list is refused too.
                if (doc.Tool == "submit" && doc.Args.Contains("\"criteria\": [\n") && !doc.Refused)
                {
                    var extra = await Call(server, "submit", """{ "item": "STORY-1", "trigger": "defined", "output": { "description": "d", "criteria": ["c"], "priority": 1 } }""");
                    extra.IsError.ShouldBeTrue(extra.Json.GetRawText());
                    extra.Json.GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("schema-invalid");
                    (await Snapshot(servers["dev-2"])).ShouldBe(before);
                }

                var reply = await Replay(server, doc, "STORY-1");
                seen.Add(doc.Tool);

                if (doc.Refused) (await Snapshot(servers["dev-2"])).ShouldBe(before, $"a refused {doc.Tool} changed the item: {doc.Args}");

                // Nothing saved: neither the description nor any criterion exists after the schema refusal.
                if (doc.Refused && doc.Args.Contains("\"defined\""))
                {
                    var context = await Call(servers["dev-2"], "get_context", """{ "item": "STORY-1", "stage": "ready" }""");
                    context.IsError.ShouldBeFalse(context.Json.GetRawText());
                    context.Json.GetRawText().ShouldNotContain("AC1");
                    context.Json.GetRawText().ShouldNotContain("Lock an account");
                }

                // The claim takes a lease for the 2 hours the workflow declares.
                if (doc.Role == "dev" && doc.Tool == "claim_next")
                {
                    var expires = reply.GetProperty("leaseExpires").GetDateTimeOffset();
                    (expires - DateTimeOffset.UtcNow).ShouldBeInRange(TimeSpan.FromMinutes(115), TimeSpan.FromMinutes(121));
                }

                if (doc.Tool == "get_item") history = reply;
                if (doc.Role == "dev-2" && doc.Tool == "claim_next" && !doc.Refused) reply.GetRawText().ShouldContain("The lock never expires.");
            }

            // Seven moves by the end: analyst claim and defined; dev claim and submitted; reviewer claim and changes-requested; dev-2 claim.
            history!.Value.GetProperty("history").GetArrayLength().ShouldBe(7);
        }
        finally
        {
            foreach (var server in servers.Values) await server.DisposeAsync();
        }
    }
}
