using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Core.Contracts;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Cli;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Tests.Cli.Run;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace AgentWorkflow.Tests.Integration;

// `aw run` end to end through the production path (RunCommand over the real host composition, file store, real signing keys).
// Agents are pwsh stubs; no real claude or ACP agent ever starts, and nothing sleeps: the only waits are a stub blocking on its cancel.
public sealed partial class RunEndToEndTests : IDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    // `aw run` frees a lease with the `release` move after every launch, so a workflow it drives declares one per claiming state.
    private const string ReleasingWorkflow = """
        roles: [dev, qa, human]
        actions:
          leave: {if: {lease-claimed-by: true}, do: [lease-release]}
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  claim: {roles: dev, lease: PT1H}
                  release: {uses: leave, roles: dev}
                  finish: {uses: leave, roles: dev, to: review}
              review:
                actions:
                  claim: {roles: qa, lease: PT1H}
                  release: {uses: leave, roles: qa}
                  pass: {uses: leave, roles: qa, to: done}
              done: {satisfies-dependencies: true}
        """;

    // The ask sample with the lease released on the way out: every launch is a new actor, so a lease kept across the question would strand the item until it expires.
    private const string AskWorkflow = """
        roles: [dev, human]
        actions:
          claim: {lease: PT1H}
          leave: {if: {lease-claimed-by: true}, do: [lease-release]}
          ask:
            roles: claimers
            to: awaiting-decision
            if: {lease-claimed-by: true}
            output: {children: {items: {types: [decision]}}}
            do: [lease-release]
          resume:
            roles: system
            on: child-settled
            to: return
            if: {children: {type: decision, all-in: {class: terminal}, min: 1}}
        label: title
        parts:
          title: {type: string, pattern: "\\S", title: Title}
          answer: {type: string, contentMediaType: text/plain, title: Answer}

        types:
          story:
            initial: backlog
            states:
              backlog:
                actions:
                  claim: {roles: dev}
                  release: {uses: leave, roles: dev}
                  ask:
                  finish: {uses: leave, roles: dev, to: done}
              awaiting-decision:
                actions:
                  resume:
              done: {satisfies-dependencies: true}
          decision:
            initial: open
            states:
              open:
                actions:
                  answer: {roles: human, to: answered, output: {schema: answer.json}}
              answered: {satisfies-dependencies: true}
        """;

    private readonly RunFixture _fx = new(ReleasingWorkflow);

    public void Dispose() => _fx.Dispose();

    [GeneratedRegex(@"eyJ[\w-]+\.[\w-]+\.[\w-]+")]
    private static partial Regex Jwt();

    // Stubs run concurrently, so each writes its own files (a shared append would race); readers gather them all.
    private string Launches => Path.Combine(_fx.Root, "launch-$id.txt");

    private string Cred => Path.Combine(_fx.Root, "cred-$id.txt");

    private string Dirs => Path.Combine(_fx.Root, "dirs-$id.txt");

    private string[] LaunchLines() => Gather("launch-*.txt");

    private string[] Gather(string pattern) => [.. Directory.GetFiles(_fx.Root, pattern).SelectMany(File.ReadAllLines)];

    private const string StubId = "$id = [guid]::NewGuid().ToString('N')";

    // Records the first prompt line, the credential it was handed and its session folder, then prints the credential as a leaking agent would.
    private (string Command, string[] Args) CliStub(string name, string extra = "")
    {
        var script = _fx.Write(name + ".ps1", $$"""
            {{StubId}}
            $in = [Console]::In.ReadToEnd()
            Add-Content -LiteralPath "{{Launches}}" -Value (($in -split "`r?`n")[0])
            Set-Content -LiteralPath "{{Cred}}" -Value $env:Identity__Credential -NoNewline
            $cfg = $args[[array]::IndexOf($args, '--mcp-config') + 1]
            Add-Content -LiteralPath "{{Dirs}}" -Value (Split-Path $cfg -Parent)
            $inFile = (Get-Content -Raw $cfg | ConvertFrom-Json).mcpServers.PSObject.Properties.Value[0].env.Identity__Credential
            Add-Content -LiteralPath "{{Launches}}" -Value ('config-credential-matches-env=' + ($inFile -eq $env:Identity__Credential))
            [Console]::Out.WriteLine('token=' + $env:Identity__Credential)
            {{extra}}
            """);
        return ("pwsh", ["-NoProfile", "-File", script]);
    }

    private Dictionary<string, string> Agent(string name, (string Command, string[] Args) stub) => new Dictionary<string, string> { [name] = RunFixture.Spec(stub.Command, stub.Args) };

    private async Task<(int Exit, string Out, string Err)> RunAsync(string[] args, RunFixture? fx = null)
    {
        fx ??= _fx;
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await RunCommand.RunAsync(() => fx.Host(stdout, args), stdout, stderr, Ct);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    // Escalation rows only restart the counter; they are not launches.
    private IEnumerable<JsonElement> LaunchRecords() =>
        Lines(_fx.Log).Select(l => JsonDocument.Parse(l).RootElement).Where(r => r.GetProperty("outcome").GetString() != "escalated");

    private string[] Lines(string path) => File.Exists(path) ? File.ReadAllLines(path) : [];

    private static string[] DevOnly(RunFixture fx, (string Command, string[] Args) stub, params string[] extra) =>
        fx.Args(new Dictionary<string, string> { ["a"] = RunFixture.Spec(stub.Command, stub.Args) }, new Dictionary<string, string> { ["dev"] = "a" }, extra);

    // Ready work across two roles is picked up with no further input.
    [Fact]
    public async Task Three_ready_items_across_two_roles_start_three_agents_without_further_input()
    {
        _fx.Item("AW-ST-1");
        _fx.Item("AW-ST-2");
        _fx.Item("AW-ST-3", "review");
        var dev = CliStub("dev-agent");
        var qa = CliStub("qa-agent");
        var agents = Agent("dev-agent", dev).Concat(Agent("qa-agent", qa)).ToDictionary();

        var (exit, stdout, _) = await RunAsync(_fx.Args(agents, new Dictionary<string, string> { ["dev"] = "dev-agent", ["qa"] = "qa-agent" }, "--Run:MaxConcurrent", "3", "--Run:Retry:Max", "1"));

        exit.ShouldBe(0, stdout);
        stdout.ShouldContain("3 agent(s) launched");
        var prompts = LaunchLines().Where(l => l.StartsWith("You are", StringComparison.Ordinal)).Order().ToArray();
        prompts.Length.ShouldBe(3, string.Join(Environment.NewLine, LaunchLines().Append(stdout)));
        prompts[0].ShouldStartWith("You are the dev for work item AW-ST-1");
        prompts[1].ShouldStartWith("You are the dev for work item AW-ST-2");
        prompts[2].ShouldStartWith("You are the qa for work item AW-ST-3");
        LaunchRecords().Select(r => r.GetProperty("item").GetString()).Order().ToList().ShouldBe(["AW-ST-1", "AW-ST-2", "AW-ST-3"], customMessage: stdout);
    }

    // After a successful start the credential is in no file the launcher keeps and on no console line.
    [Fact]
    public async Task The_credential_reaches_the_agent_and_nothing_the_launcher_keeps()
    {
        _fx.Item("AW-ST-1");

        var (exit, stdout, stderr) = await RunAsync(DevOnly(_fx, CliStub("a"), "--Run:Retry:Max", "1"));

        exit.ShouldBe(0, stdout + stderr);
        var credential = Gather("cred-*.txt").Single();
        Jwt().IsMatch(credential).ShouldBeTrue("the stub was handed a signed credential, so the scan below is not vacuous");
        LaunchLines().ShouldContain("config-credential-matches-env=True");
        var transcripts = Directory.GetFiles(Path.Combine(_fx.Root, "run", "transcripts"));
        transcripts.ShouldNotBeEmpty();
        File.ReadAllText(transcripts[0]).ShouldContain("token=[redacted]");

        var kept = new[] { File.ReadAllText(_fx.Log), stdout, stderr }.Concat(Directory.GetFiles(_fx.Root, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetFileName(f).StartsWith("cred-", StringComparison.Ordinal) && !Path.GetFileName(f).StartsWith("acp-cred-", StringComparison.Ordinal) && !Path.GetFileName(f).StartsWith("launch-", StringComparison.Ordinal) && !Path.GetFileName(f).StartsWith("dirs-", StringComparison.Ordinal) && !f.Contains(Path.Combine("store", ""), StringComparison.Ordinal))
            .Select(File.ReadAllText));
        foreach (var text in kept)
        {
            text.ShouldNotContain(credential);
            Jwt().IsMatch(text).ShouldBeFalse();
        }

        var sessionDirs = Gather("dirs-*.txt");
        sessionDirs.ShouldNotBeEmpty();
        sessionDirs.ShouldAllBe(d => !Directory.Exists(d));
    }

    [Fact]
    public async Task A_failed_start_leaves_no_credential_behind_either()
    {
        _fx.Item("AW-ST-1");

        var (exit, stdout, stderr) = await RunAsync(_fx.Args(Agent("a", ("aw-no-such-executable", [])), new Dictionary<string, string> { ["dev"] = "a" }, "--Run:Retry:Max", "1"));

        exit.ShouldBe(0, stdout + stderr);
        stdout.ShouldContain("1 agent(s) launched");
        File.Exists(_fx.Log).ShouldBeTrue();
        foreach (var text in new[] { File.ReadAllText(_fx.Log), stdout, stderr }.Concat(Directory.GetFiles(_fx.Root, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.Combine("store", ""), StringComparison.Ordinal)).Select(File.ReadAllText)))
        {
            Jwt().IsMatch(text).ShouldBeFalse();
        }
    }

    // The run log is operating state. By default a restart forgets it; Run:ResumeCounters rebuilds counters from it.
    private void SeedLog(string item, int records)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_fx.Log)!);
        var line = $$"""{"item":"{{item}}","role":"dev","agent":"a","actor":"dev-run1","attempt":1,"startedAt":"2030-01-01T00:00:00+00:00","endedAt":"2030-01-01T00:00:01+00:00","outcome":"noChange","exit":"completed","cap":null,"tokens":"unknown","turns":"unknown","transcript":null}""";
        File.AppendAllLines(_fx.Log, Enumerable.Repeat(line, records));
    }

    private int LaunchesOf(string item) => LaunchLines().Count(l => l.StartsWith("You are the dev for work item " + item, StringComparison.Ordinal));

    [Fact]
    public async Task Counters_reset_on_restart_by_default_so_a_prior_log_does_not_cap_the_item()
    {
        _fx.Item("AW-ST-1");
        SeedLog("AW-ST-1", 2);

        var (exit, stdout, _) = await RunAsync(DevOnly(_fx, CliStub("a"), "--Run:Retry:Max", "2"));

        exit.ShouldBe(0, stdout);
        LaunchesOf("AW-ST-1").ShouldBe(2, stdout);
        stdout.ShouldNotContain("Run log unreadable");
    }

    [Fact]
    public async Task Resumed_counters_enforce_the_retry_cap_across_a_restart()
    {
        _fx.Item("AW-ST-1");
        _fx.Item("AW-ST-2");
        SeedLog("AW-ST-1", 2);
        SeedLog("AW-ST-2", 1);

        var (exit, stdout, _) = await RunAsync(DevOnly(_fx, CliStub("a"), "--Run:Retry:Max", "2", "--Run:ResumeCounters", "true"));

        exit.ShouldBe(0, stdout);
        LaunchesOf("AW-ST-1").ShouldBe(0);
        LaunchesOf("AW-ST-2").ShouldBe(1);
        stdout.ShouldContain("Escalating AW-ST-1: 2 attempts without progress");
        stdout.ShouldContain("Escalating AW-ST-2: 2 attempts without progress");
        stdout.ShouldContain("1 agent(s) launched, 2 escalated");
    }

    [Fact]
    public async Task A_missing_log_with_resume_on_resets_counters_warns_and_runs()
    {
        _fx.Item("AW-ST-1");

        var (exit, stdout, _) = await RunAsync(DevOnly(_fx, CliStub("a"), "--Run:Retry:Max", "2", "--Run:ResumeCounters", "true"));

        exit.ShouldBe(0, stdout);
        stdout.ShouldContain("Run log unreadable; attempt counters start at 0.");
        LaunchesOf("AW-ST-1").ShouldBe(2, stdout);
    }

    [Fact]
    public async Task An_unreadable_log_with_resume_on_resets_counters_warns_and_runs()
    {
        _fx.Item("AW-ST-1");
        Directory.CreateDirectory(_fx.Log);

        var (exit, stdout, _) = await RunAsync(DevOnly(_fx, CliStub("a"), "--Run:Retry:Max", "2", "--Run:ResumeCounters", "true"));

        exit.ShouldBe(0, stdout);
        stdout.ShouldContain("Run log unreadable; attempt counters start at 0.");
        LaunchesOf("AW-ST-1").ShouldBe(2, stdout);
    }

    // A retry-limit escalation parks the item behind a decision; once a human answers, the next run works it again.
    [Fact]
    public async Task An_escalated_item_is_picked_up_again_by_the_next_run_after_a_human_answers()
    {
        using var fx = new RunFixture(AskWorkflow);
        fx.Write("answer.json", """{"type":"object","additionalProperties":false,"properties":{"answer":{"type":"string"}}}""");
        fx.Item("AW-ST-1", "backlog");
        var stub = CliStub("a");

        var first = await RunAsync(DevOnly(fx, stub, "--Run:Retry:Max", "1"), fx);

        first.Exit.ShouldBe(0, first.Out);
        first.Out.ShouldContain("Escalating AW-ST-1", customMessage: first.Out);
        File.ReadAllText(fx.NotePath("AW-ST-1")).ShouldContain("\"state\": \"awaiting-decision\"", customMessage: first.Out);
        var decision = Directory.GetFiles(fx.Store, "*.json").Select(Path.GetFileNameWithoutExtension).Single(n => n != "AW-ST-1")!;
        LaunchesOf("AW-ST-1").ShouldBe(1);

        // Parked: a run while the question is open starts nothing.
        var parked = await RunAsync(DevOnly(fx, stub, "--Run:Retry:Max", "1"), fx);
        parked.Out.ShouldContain("0 agent(s) launched");

        using (var host = fx.Host(TextWriter.Null, DevOnly(fx, stub)))
        {
            var answered = await host.Services.GetRequiredService<EngineRunSessions>().For("human", "tester").Submit
                .RunAsync(decision, JsonSerializer.SerializeToElement(new { answer = "carry on" }), "answer", false, Ct);
            answered.IsOk.ShouldBeTrue();
        }

        File.ReadAllText(fx.NotePath("AW-ST-1")).ShouldContain("\"state\": \"backlog\"");
        var second = await RunAsync(DevOnly(fx, stub, "--Run:Retry:Max", "1"), fx);

        second.Exit.ShouldBe(0, second.Out);
        second.Out.ShouldContain("1 agent(s) launched");
        LaunchesOf("AW-ST-1").ShouldBe(2, second.Out);
    }

    // The run log, stop file and session folders are not workflow state; losing them mid-run leaves the store whole.
    [Fact]
    public async Task Deleting_run_files_and_session_folders_mid_run_leaves_the_store_complete()
    {
        _fx.Item("AW-ST-1");
        var runDir = Path.GetDirectoryName(_fx.Log)!;
        Directory.CreateDirectory(runDir);
        File.WriteAllText(Path.Combine(runDir, "extra.txt"), "x");
        var stub = CliStub("a", $"""
            Remove-Item -LiteralPath '{runDir}' -Recurse -Force
            Remove-Item -LiteralPath '{_fx.StopFile}' -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath (Split-Path $cfg -Parent) -Recurse -Force
            """);

        var (exit, stdout, stderr) = await RunAsync(DevOnly(_fx, stub, "--Run:Retry:Max", "1"));

        exit.ShouldBe(0, stdout + stderr);
        stdout.ShouldContain("1 agent(s) launched");
        Gather("dirs-*.txt").ShouldAllBe(d => !Directory.Exists(d));
        var note = File.ReadAllText(_fx.NotePath("AW-ST-1"));
        note.ShouldContain("\"state\": \"open\"");
        note.ShouldContain("\"title\": \"AW-ST-1\"");
        (await new FileStateStore(_fx.Store).Get("AW-ST-1", Ct))!.Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBeNull();
        // Closed plan-log markers stay for the sweep age before the next close removes them.
        Directory.GetFiles(_fx.Store, "*.json", SearchOption.AllDirectories).Select(Path.GetFileName).Where(n => !n!.EndsWith(".closed.json", StringComparison.Ordinal)).ShouldBe(["AW-ST-1.json"]);

        var dry = await RunAsync(DevOnly(_fx, stub, "--dry-run", "true"));
        dry.Out.ShouldContain("would start AW-ST-1 as dev via agent 'a'");
    }

    // US-179: a dry run is read-only, so a claim's `before` command (here one that writes a marker file) is not run.
    [Fact]
    public async Task A_dry_run_runs_no_before_command_and_a_real_run_does()
    {
        using var fx = new RunFixture("""
            roles: [dev, human]
            actions:
              leave: {if: {lease-claimed-by: true}, do: [lease-release]}
            types:
              story:
                initial: open
                states:
                  open:
                    actions:
                      claim: {roles: dev, lease: PT1H, before: [mark]}
                      release: {uses: leave, roles: dev}
                      finish: {uses: leave, roles: dev, to: done}
                  done: {satisfies-dependencies: true}
            """);
        fx.Item("AW-ST-1");
        var marker = Path.Combine(fx.Root, "before-ran.txt");
        var slashed = marker.Replace(Path.DirectorySeparatorChar, '/'); // double-quoted YAML would read backslashes as escapes
        var catalog = fx.Write("commands.yaml", $$"""
            commands:
              mark:
                executable:
                  name: pwsh
                  args: [-NoProfile, -Command, "Add-Content -LiteralPath '{{slashed}}' -Value x"]
                timeout: 1m
                env: [PATH, HOME, USERPROFILE, APPDATA, LOCALAPPDATA, TEMP, TMP, SystemRoot, ProgramFiles, DOTNET_ROOT]
            """);
        var stub = CliStub("a");

        var dry = await RunAsync([.. DevOnly(fx, stub, "--dry-run", "true"), "--Commands:Path", catalog], fx);

        dry.Out.ShouldContain("would start AW-ST-1 as dev via agent 'a'", customMessage: $"exit={dry.Exit} err={dry.Err}");
        File.Exists(marker).ShouldBeFalse("a dry run runs no before command");

        var real = await RunAsync([.. DevOnly(fx, stub, "--Run:Retry:Max", "1"), "--Commands:Path", catalog], fx);

        real.Exit.ShouldBe(0, real.Out);
        File.Exists(marker).ShouldBeTrue("the claim ran its before command, so the test would notice a dry run that did too");
    }

    // A minimal ACP agent on stdio: initialize, session/new (records the credential its server config carries), then holds the prompt until cancelled.
    private (string Command, string[] Args) AcpStub(string name)
    {
        var script = _fx.Write(name + ".ps1", $$"""
            {{StubId}}
            function Send($o) { [Console]::Out.WriteLine(($o | ConvertTo-Json -Compress -Depth 10)) }
            function Reply($id, $result) { Send @{ jsonrpc = '2.0'; id = $id; result = $result } }
            while ($true) {
              $line = [Console]::In.ReadLine()
              if ($null -eq $line) { break }
              $m = $line | ConvertFrom-Json
              if ($m.method -eq 'initialize') {
                Reply $m.id @{ protocolVersion = 1; agentCapabilities = @{ loadSession = $false } }
              } elseif ($m.method -eq 'session/new') {
                $viaMcp = ($m.params.mcpServers[0].env | Where-Object { $_.name -eq 'Identity__Credential' }).value
                Add-Content -LiteralPath "{{Launches}}" -Value ('acp-credential-present=' + ($viaMcp.Length -gt 0))
                Add-Content -LiteralPath "{{Launches}}" -Value ('acp-lease=' + ((Get-Content -Raw '{{_fx.NotePath("AW-ST-2")}}') -match 'qa-run'))
                Set-Content -LiteralPath "{{Path.Combine(_fx.Root, "acp-cred-$id.txt")}}" -Value $viaMcp -NoNewline
                Reply $m.id @{ sessionId = 'sess-1' }
              } elseif ($m.method -eq 'session/prompt') {
                $promptId = $m.id
              } elseif ($m.method -eq 'session/cancel') {
                Reply $promptId @{ stopReason = 'cancelled' }
              }
            }
            """);
        return ("pwsh", ["-NoProfile", "-File", script]);
    }

    // One run drives a cli-kind role and an acp-kind role; each gets its identity, its lease, its cap and a record.
    [Fact]
    public async Task A_cli_role_and_an_acp_role_run_together_with_identity_lease_cap_and_record()
    {
        _fx.Item("AW-ST-1");
        _fx.Item("AW-ST-2", "review");
        var cli = CliStub("cli-agent", $"Add-Content -LiteralPath \"{Launches}\" -Value ('cli-lease=' + ((Get-Content -Raw '{_fx.NotePath("AW-ST-1")}') -match 'dev-run'))");
        var acp = AcpStub("acp-agent");
        var agents = Agent("cli-agent", cli).Concat(Agent("acp-agent", acp)).ToDictionary();

        var (exit, stdout, stderr) = await RunAsync(_fx.Args(agents, new Dictionary<string, string> { ["dev"] = "cli-agent", ["qa"] = "acp-agent" },
            "--Run:Agents:acp-agent:Kind", "acp", "--Run:MaxConcurrent", "2", "--Run:Retry:Max", "1", "--Run:Roles:qa:Limits:WallClock", "00:00:05"));

        exit.ShouldBe(0, stdout + stderr);
        stdout.ShouldContain("2 agent(s) launched");
        var seen = LaunchLines();
        seen.ShouldContain("config-credential-matches-env=True");
        seen.ShouldContain("cli-lease=True");
        seen.ShouldContain("acp-credential-present=True");
        seen.ShouldContain("acp-lease=True");
        Jwt().IsMatch(Gather("acp-cred-*.txt").Single()).ShouldBeTrue();

        var records = LaunchRecords().ToDictionary(r => r.GetProperty("item").GetString()!);
        records.Keys.Order().ShouldBe(["AW-ST-1", "AW-ST-2"]);
        records["AW-ST-1"].GetProperty("agent").GetString().ShouldBe("cli-agent");
        records["AW-ST-1"].GetProperty("exit").GetString().ShouldBe("completed");
        records["AW-ST-2"].GetProperty("agent").GetString().ShouldBe("acp-agent");
        records["AW-ST-2"].GetProperty("exit").GetString().ShouldBe("capReached");
        records["AW-ST-2"].GetProperty("cap").GetString().ShouldBe("wallClock");
        records["AW-ST-2"].GetProperty("tokens").GetString().ShouldBe("unknown");
        records.Values.ShouldAllBe(r => r.GetProperty("transcript").ValueKind == JsonValueKind.String);
        foreach (var text in new[] { File.ReadAllText(_fx.Log), stdout, stderr })
        {
            Jwt().IsMatch(text).ShouldBeFalse();
        }

        File.ReadAllText(_fx.NotePath("AW-ST-2")).ShouldNotContain("lease:");
    }
}
