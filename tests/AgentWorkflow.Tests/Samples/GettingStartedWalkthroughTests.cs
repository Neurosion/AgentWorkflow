using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Cli.Orchestration.Options;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Mcp.Reading;
using AgentWorkflow.Tests.Security;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// docs/getting-started.md is run: its workflow block loads, and its tool calls are replayed against an in-process server
// as the roles the prose names. A reply the doc shows must match what the server returns.
public sealed partial class GettingStartedWalkthroughTests : IDisposable
{
    private static readonly string DocPath = Path.Combine(SourceTree.Root, "docs", "getting-started.md");
    private static readonly string[] CallRoles = ["dev", "dev", "dev", "dev", "reviewer", "reviewer"];

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-walkthrough").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [GeneratedRegex(@"```yaml\r?\n(?<body>.*?)```", RegexOptions.Singleline)]
    private static partial Regex YamlBlock();

    // A documented call: "**The <role> calls** `<tool>`:" with a json block, then "**The server replies:**" or "**The server refuses:**" with a json block.
    [GeneratedRegex(@"\*\*The (?<role>[a-z-]+) calls\*\* `(?<tool>create_item|claim_next|submit)`:\s*```json\r?\n(?<args>.*?)```\s*\*\*The server (?<kind>replies|refuses):\*\*\s*```json\r?\n(?<reply>.*?)```", RegexOptions.Singleline)]
    private static partial Regex Call();

    private sealed record DocCall(string Tool, string Args, string Reply, string Role, bool Refused);

    private static string Doc() => File.ReadAllText(DocPath);

    private static string Workflow(string doc) => YamlBlock().Match(doc).Groups["body"].Value;

    private static List<DocCall> Calls(string doc)
    {
        var calls = Call().Matches(doc)
            .Select(m => new DocCall(m.Groups["tool"].Value, m.Groups["args"].Value, m.Groups["reply"].Value, m.Groups["role"].Value, m.Groups["kind"].Value == "refuses"))
            .ToList();
        calls.Select(c => c.Role).ShouldBe(CallRoles, "the walkthrough shows one call per role in CallRoles; update both together");
        return calls;
    }

    private string Lay(string doc)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "schemas"));
        File.Copy(
            Path.Combine(SourceTree.Root, "samples", "schemas", "getting-started.task-create.json"),
            Path.Combine(_dir, "schemas", "getting-started.task-create.json"), overwrite: true);
        var path = Path.Combine(_dir, "workflow.yaml");
        File.WriteAllText(path, Workflow(doc));
        return path;
    }

    // Comments and column alignment differ between the doc and the sample; the sample may not name markdown (NoStoreSyntaxTests), the doc does.
    private static string Normal(string s)
    {
        var lines = s.Replace("\r\n", "\n").Split('\n')
            .Select(l => Regex.Replace(Regex.Replace(l, @"\s#.*$", ""), @"\s+", " ").Trim())
            .Where(l => l.Length > 0);
        return string.Join('\n', lines).Replace("text/markdown", "text/plain");
    }

    // TC-W1
    [Fact]
    public void The_doc_workflow_is_the_sample_and_loads()
    {
        var doc = Workflow(Doc());
        Normal(doc).ShouldBe(Normal(File.ReadAllText(Path.Combine(SourceTree.Root, "samples", "getting-started.workflow.yaml"))));
        var loaded = EngineWorld.Load(Lay(Doc()));
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Message);
    }

    [GeneratedRegex(@",?\s*\.\.\.\s*(?=[}\]])")]
    private static partial Regex Elision();

    // The documented reply as JSON: trailing `...` elisions dropped; a `"..."` value is skipped at compare time.
    private static JsonElement Shown(string reply)
    {
        var text = Elision().Replace(reply, "");
        return JsonDocument.Parse(text).RootElement;
    }

    // Every member the doc shows must equal the server's; the server may carry more (arrays are compared by position).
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

    // The guide's workflow served in process: one server per (role, actor), all over one store.
    private async Task<(EngineWorld World, Dictionary<string, TestServer> Servers)> Boot(string doc, params (string Role, string Actor)[] actors)
    {
        var workflow = Lay(doc);
        var store = new FileStateStore(Directory.CreateDirectory(Path.Combine(_dir, "items")).FullName);
        var built = EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(_dir, "plans")), workflow, workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Message);
        var config = new Dictionary<string, string?>
        {
            ["Workflows:default:Path"] = workflow,
            ["Session:PublicKeyPath"] = TestKeys.Primary.PublicKeyPath,
            ["CallLog:Enabled"] = "false",
        };
        var servers = new Dictionary<string, TestServer>();
        foreach (var (role, actor) in actors)
            servers[actor] = await TestServer.StartAsync(role, actor, replace: s => built.Value!.UseFor(s), config: config);
        return (built.Value!, servers);
    }

    private static async Task<JsonElement> Send(TestServer server, string tool, object args, bool refused = false)
    {
        var result = await server.CallAsync(tool, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(args))!.ToDictionary(p => p.Key, p => (object?)p.Value));
        result.IsError.ShouldBe(refused, TestServer.Json(result).GetRawText());
        return TestServer.Json(result);
    }

    private static readonly object CreateTask = new { type = "task", output = new { title = "Write a hello-world page", description = "Add a page that says hello." } };

    private async Task Walk(string doc, Func<Dictionary<string, TestServer>, Task>? after = null)
    {
        Dictionary<string, TestServer> servers = [];
        try
        {
            (_, servers) = await Boot(doc, [.. CallRoles.Distinct().Select(r => (r, r + "-1"))]);

            var step = 0;
            string? created = null;
            foreach (var call in Calls(doc))
            {
                step++;
                var where = $"step {step}: {call.Tool} {call.Args} as {call.Role}";
                var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(call.Args)!.ToDictionary(p => p.Key, p => (object?)p.Value);
                var result = await servers[call.Role + "-1"].CallAsync(call.Tool, args);
                var json = TestServer.Json(result);
                var actual = json.GetRawText();

                result.IsError.ShouldBe(call.Refused, $"{where}: {actual}");
                Contains(Shown(call.Reply), json, "", where);

                // The reviewer reads what the dev wrote: the claim reply carries the created description.
                if (call.Tool == "claim_next" && call.Role == "reviewer")
                {
                    var description = JsonDocument.Parse(created!).RootElement.GetProperty("output").GetProperty("description").GetString();
                    json.GetProperty("context").GetProperty("parts").GetProperty("description").GetString().ShouldBe(description, $"{where}: reviewer does not read the description");
                }

                if (call.Tool == "create_item") created = call.Args;
            }

            if (after is not null) await after(servers);
        }
        finally
        {
            foreach (var server in servers.Values) await server.DisposeAsync();
        }
    }

    // TC-W2
    [Fact]
    public Task Two_roles_replay_the_documented_calls_and_get_the_documented_replies() => Walk(Doc());

    private static readonly string[] CountWords = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten"];

    // TC-F1, TC-F2: step 7 states the history length and names the triggers; the replay (refused approve included) records exactly those.
    [Fact]
    public async Task Step7_history_matches_the_replay()
    {
        var doc = Doc().Replace("\r\n", "\n");
        var sentence = Regex.Match(doc, @"[^\n.]*\bin its history:[^\n]*").Value;
        sentence.ShouldNotBeNullOrEmpty("step 7 must state the history");
        var listed = Regex.Matches(sentence.Split("in its history:")[1].Split(". ")[0], "`([^`]+)`").Select(m => m.Groups[1].Value).ToList();
        var statedCount = Regex.Match(sentence, @"\b(?<n>\d+|" + string.Join('|', CountWords) + @")\b (?:entries|moves) in its history").Groups["n"].Value;
        statedCount.ShouldNotBeNullOrEmpty("step 7 must state a count before 'in its history'");
        var count = int.TryParse(statedCount, out var digits) ? digits : Array.IndexOf(CountWords, statedCount);

        await Walk(doc, async servers =>
        {
            var item = await Send(servers["reviewer-1"], "get_item", new { item = "DEMO-1", include = new[] { "history" } });
            var triggers = item.GetProperty("history").EnumerateArray().Select(h => h.GetProperty("trigger").GetString()!.Split('/')[^1]).ToList();
            triggers.Count.ShouldBe(count, item.GetRawText());
            triggers.ShouldBe(listed);
        });
    }

    // TC-W3
    [Theory]
    [InlineData("\"trigger\": \"ready-for-review\",\n  \"output\": {}", "\"trigger\": \"ready-for-reviw\",\n  \"output\": {}", "step 3")]
    [InlineData("\"state\": \"done\"", "\"state\": \"in-review\"", "step 6")]
    [InlineData("\"parts\": {\n      \"description\": \"Add a page that says hello.\"", "\"parts\": {\n      \"description\": \"Add a page that says goodbye.\"", "step 2")]
    [InlineData("\"trigger\": \"ready-for-review\",\n      \"to\": \"in-review\"", "\"trigger\": \"ready-for-review\",\n      \"to\": \"done\"", "step 2")]
    [InlineData("\"from\": \"in-review\",\n      \"to\": \"done\"", "\"from\": \"open\",\n      \"to\": \"done\"", "step 6")]
    [InlineData("\"message\": \"No action for 'submit' in state 'in-review'.\"", "\"message\": \"Nope.\"", "step 4")]
    public async Task A_drifted_step_fails_the_walkthrough_and_names_the_step(string from, string to, string step)
    {
        var doc = Doc().Replace("\r\n", "\n");
        doc.Split(from).Length.ShouldBe(2, "a drift fragment must match exactly once in the doc");
        var drifted = doc.Replace(from, to);

        string? failure = null;
        try
        {
            await Walk(drifted);
        }
        catch (ShouldAssertException e)
        {
            failure = e.Message;
        }

        failure.ShouldNotBeNull("the drifted doc still passed");
        failure.ShouldContain(step);
    }

    private static readonly (string State, string Role, string Holds)[] HeldStates = [("in-progress", "dev", "open"), ("in-review", "reviewer", "in-review")];

    public static TheoryData<string, string, string> HeldRows => new(HeldStates.Select(h => (h.State, h.Role, h.Holds)));

    // Takes DEMO-1 to `state` and leaves the role's actor holding it.
    private static async Task<JsonElement> Hold(IReadOnlyDictionary<string, TestServer> servers, string state)
    {
        await Send(servers["dev-1"], "create_item", CreateTask);
        var claimed = await Send(servers["dev-1"], "claim_next", new { });
        if (state == "in-progress") return claimed;
        await Send(servers["dev-1"], "submit", new { item = "DEMO-1", trigger = "ready-for-review", output = new { } });
        return await Send(servers["reviewer-1"], "claim_next", new { });
    }

    private static async Task<JsonElement> Item(TestServer server) => await Send(server, "get_item", new { item = "DEMO-1" });

    // TC-R1
    [Theory]
    [MemberData(nameof(HeldRows))]
    public async Task Release_frees_each_held_state_and_the_same_role_claims_again(string state, string role, string stateAfter)
    {
        var (_, servers) = await Boot(Doc(), ("dev", "dev-1"), ("reviewer", "reviewer-1"));
        try
        {
            await Hold(servers, state);
            var holder = servers[role + "-1"];
            (await Item(holder)).GetProperty("lease").GetProperty("live").GetBoolean().ShouldBeTrue();

            await Send(holder, "submit", new { item = "DEMO-1", trigger = "release", output = new { } });

            var item = await Item(holder);
            item.TryGetProperty("lease", out var lease).ShouldBeFalse(lease.ToString());
            item.GetProperty("state").GetString().ShouldBe(stateAfter);
            (await Send(holder, "claim_next", new { })).GetProperty("item").GetString().ShouldBe("DEMO-1");
        }
        finally
        {
            foreach (var server in servers.Values) await server.DisposeAsync();
        }
    }

    // TC-R2
    [Theory]
    [MemberData(nameof(HeldRows))]
    public async Task The_launcher_release_path_returns_no_refusal_and_frees_the_item(string state, string role, string stateAfter)
    {
        var (world, servers) = await Boot(Doc(), ("dev", "dev-1"), ("reviewer", "reviewer-1"));
        try
        {
            await Hold(servers, state);
            var options = new RunOptions();
            var work = new EngineRunWork(world, new EngineRunSessions(world, options), options);

            var refusals = await work.ReleaseAsync(role, role + "-1", "DEMO-1", TestContext.Current.CancellationToken);

            refusals.ShouldBeEmpty(string.Join("; ", refusals.Select(v => v.Message)));
            var item = await Item(servers[role + "-1"]);
            item.TryGetProperty("lease", out var lease).ShouldBeFalse(lease.ToString());
            item.GetProperty("state").GetString().ShouldBe(stateAfter);
        }
        finally
        {
            foreach (var server in servers.Values) await server.DisposeAsync();
        }
    }

    // TC-R3
    [Fact]
    public void Every_held_state_has_a_release_that_uses_leave()
    {
        var actions = EngineWorld.Load(Path.Combine(SourceTree.Root, "samples", "getting-started.workflow.yaml")).Value!.Actions;
        string? Trigger(ActionDefinition a) => a.On.Data is { } d && d.TryGetValue("trigger", out var t) ? t?.ToString() : null;
        bool Takes(ActionDefinition a) => a.Do?.Any(c => c.Name == "lease-take") == true;
        string Target(ActionDefinition a) => a.Do!.FirstOrDefault(c => c.Name == "transition")?.Inputs?["to"]?.ToString() ?? a.From;

        // A state a claim action leaves the item in (`start` lands in `in-progress`; `review` holds `in-review` in place).
        var held = actions.Where(Takes).Select(Target).Distinct().Order().ToList();

        held.ShouldBe(["in-progress", "in-review"], "the held states of the sample; a new claim state must come with its own release");
        foreach (var state in held)
        {
            var release = actions.Where(a => a.From == state && Trigger(a) == "release").ToList();
            release.Count.ShouldBe(1, $"{state} needs one `release` action");
            release[0].Do!.Select(c => c.Name).ShouldContain("lease-release", $"{state}: release frees the lease");
            release[0].If!.Select(c => c.Name).ShouldContain("lease-claimed-by", $"{state}: only the holder releases");
        }
    }

    // TC-R4
    [Theory]
    [InlineData("reviewer", "reviewer-1")]
    [InlineData("dev", "dev-2")]
    public async Task A_release_by_someone_who_does_not_hold_the_item_is_refused(string role, string actor)
    {
        var (_, servers) = await Boot(Doc(), ("dev", "dev-1"), (role, actor));
        try
        {
            await Hold(servers, "in-progress");

            await Send(servers[actor], "submit", new { item = "DEMO-1", trigger = "release", output = new { } }, refused: true);

            var item = await Item(servers["dev-1"]);
            item.GetProperty("state").GetString().ShouldBe("in-progress");
            item.GetProperty("lease").GetProperty("holder").GetString().ShouldBe("dev-1");
            item.GetProperty("lease").GetProperty("live").GetBoolean().ShouldBeTrue();
        }
        finally
        {
            foreach (var server in servers.Values) await server.DisposeAsync();
        }
    }

    // TC-R5
    [Theory]
    [InlineData("output")]
    [InlineData("open")]
    [InlineData("done")]
    [InlineData("twice")]
    public async Task A_release_with_output_or_nothing_held_is_refused(string row)
    {
        var (_, servers) = await Boot(Doc(), ("dev", "dev-1"), ("reviewer", "reviewer-1"));
        try
        {
            var dev = servers["dev-1"];
            object release = new { item = "DEMO-1", trigger = "release", output = new { } };
            switch (row)
            {
                case "output":
                    await Hold(servers, "in-progress");
                    await Send(dev, "submit", new { item = "DEMO-1", trigger = "release", output = new { x = 1 } }, refused: true);
                    (await Item(dev)).GetProperty("lease").GetProperty("live").GetBoolean().ShouldBeTrue();
                    break;
                case "open":
                    await Send(dev, "create_item", CreateTask);
                    await Send(dev, "submit", release, refused: true);
                    (await Item(dev)).GetProperty("state").GetString().ShouldBe("open");
                    break;
                case "done":
                    await Hold(servers, "in-review");
                    await Send(servers["reviewer-1"], "submit", new { item = "DEMO-1", trigger = "approve", output = new { } });
                    await Send(servers["reviewer-1"], "submit", release, refused: true);
                    (await Item(dev)).GetProperty("state").GetString().ShouldBe("done");
                    break;
                default:
                    await Hold(servers, "in-progress");
                    await Send(dev, "submit", release);
                    await Send(dev, "submit", release, refused: true);
                    (await Item(dev)).GetProperty("state").GetString().ShouldBe("open");
                    break;
            }
        }
        finally
        {
            foreach (var server in servers.Values) await server.DisposeAsync();
        }
    }

    // TC-R6
    [Fact]
    public async Task A_dev_release_keeps_the_description_for_the_next_dev()
    {
        var (_, servers) = await Boot(Doc(), ("dev", "dev-1"), ("dev", "dev-2"));
        try
        {
            await Hold(servers, "in-progress");
            await Send(servers["dev-1"], "submit", new { item = "DEMO-1", trigger = "release", output = new { } });

            var claimed = await Send(servers["dev-2"], "claim_next", new { });

            claimed.GetProperty("item").GetString().ShouldBe("DEMO-1");
            claimed.GetProperty("context").GetProperty("parts").GetProperty("description").GetString().ShouldBe("Add a page that says hello.");
        }
        finally
        {
            foreach (var server in servers.Values) await server.DisposeAsync();
        }
    }
}
