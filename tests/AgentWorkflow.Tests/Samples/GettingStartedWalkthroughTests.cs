using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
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

    private async Task Walk(string doc)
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
        try
        {
            foreach (var role in CallRoles.Distinct())
                servers[role] = await TestServer.StartAsync(role, role + "-1", replace: s => built.Value!.UseFor(s), config: config);

            var step = 0;
            string? created = null;
            foreach (var call in Calls(doc))
            {
                step++;
                var where = $"step {step}: {call.Tool} {call.Args} as {call.Role}";
                var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(call.Args)!.ToDictionary(p => p.Key, p => (object?)p.Value);
                var result = await servers[call.Role].CallAsync(call.Tool, args);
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
        }
        finally
        {
            foreach (var server in servers.Values) await server.DisposeAsync();
        }
    }

    // TC-W2
    [Fact]
    public Task Two_roles_replay_the_documented_calls_and_get_the_documented_replies() => Walk(Doc());

    // TC-W3
    [Theory]
    [InlineData("{ \"item\": \"DEMO-1\", \"trigger\": \"ready-for-review\", \"output\": {} }", "{ \"item\": \"DEMO-1\", \"trigger\": \"ready-for-reviw\", \"output\": {} }", "step 3")]
    [InlineData("\"state\": \"done\"", "\"state\": \"in-review\"", "step 6")]
    [InlineData("\"parts\": { \"description\": \"Add a page that says hello.\" }", "\"parts\": { \"description\": \"Add a page that says goodbye.\" }", "step 2")]
    [InlineData("{ \"trigger\": \"ready-for-review\", \"to\": \"in-review\" }", "{ \"trigger\": \"ready-for-review\", \"to\": \"done\" }", "step 2")]
    [InlineData("{ \"item\": \"DEMO-1\", \"from\": \"in-review\", \"to\": \"done\" }", "{ \"item\": \"DEMO-1\", \"from\": \"open\", \"to\": \"done\" }", "step 6")]
    [InlineData("\"message\": \"No action for 'submit' in state 'in-review'.\"", "\"message\": \"Nope.\"", "step 4")]
    public async Task A_drifted_step_fails_the_walkthrough_and_names_the_step(string from, string to, string step)
    {
        var doc = Doc().Replace("\r\n", "\n");
        doc.ShouldContain(from);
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
}
