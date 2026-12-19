using System.Diagnostics;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

public class ProcessCommandTests : IDisposable
{
    private static readonly string Probe = Path.Combine(AppContext.BaseDirectory, "probe",
        OperatingSystem.IsWindows() ? "ProbeTool.exe" : "ProbeTool");

    // Variables the apphost needs to find the runtime; everything else must stay out of the child.
    private static readonly string[] RuntimeEnv = ["SystemRoot", "DOTNET_ROOT", "HOME", "PATH"];

    private sealed class Buffer : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("probe").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static ProcessCommandDefinition Def(
        string[] args, Dictionary<string, string>? patterns = null, int[]? ok = null, bool json = false,
        TimeSpan? timeout = null, string[]? env = null, int max = 65536) =>
        new("probe", Effect.Reads, Probe, args, patterns ?? [], ok ?? [0], json, timeout, env ?? RuntimeEnv, max);

    private static CommandContext Ctx(params (string, object?)[] inputs) =>
        new(new ItemSnapshot("i", "open", new Dictionary<string, object?>(), 1), "me",
            inputs.ToDictionary(i => i.Item1, i => i.Item2), new Buffer());

    private static Task<Outcome<CommandResult>> Run(ProcessCommandDefinition def, params (string, object?)[] inputs) =>
        Reg(def).Invoke("probe", Ctx(inputs), CancellationToken.None);

    private static ICommandRegistry Reg(ProcessCommandDefinition def, TimeSpan? defaultTimeout = null) =>
        CommandRegistry.Build([new ProcessCommandSource([def])], defaultTimeout).Value!;

    private static readonly TimeSpan PollDeadline = TimeSpan.FromSeconds(30);

    private static async Task<bool> Gone(int pid)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < PollDeadline)
        {
            if (!IsRunning(pid)) return true;
            await Task.Delay(50);
        }
        return false;
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
    }

    private static async Task<string> ReadWhenExists(string path)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < PollDeadline)
        {
            try
            {
                if (File.Exists(path) && await File.ReadAllTextAsync(path) is { Length: > 0 } text) return text;
            }
            catch (IOException) { }
            await Task.Delay(50);
        }
        throw new InvalidOperationException($"{path} never written");
    }

    [Fact]
    public void ProbeToolIsBuiltBesideTests() => File.Exists(Probe).ShouldBeTrue(Probe);

    [Fact]
    public async Task LiteralArgsAndSubstitution()
    {
        var def = Def(["echo", "lit", "id-{id}", "{id}{id}", "{unknown}"], new() { ["id"] = "[0-9]+" }, json: true);
        var r = await Run(def, ("id", 42));
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        ((IReadOnlyList<object?>)r.Value!.Value!).ShouldBe(["lit", "id-42", "4242", "{unknown}"]);
    }

    [Fact]
    public async Task InvalidInputSpawnsNothing()
    {
        var marker = Path.Combine(_dir, "marker");
        var def = Def(["marker", marker + "{name}"], new() { ["name"] = "[a-z]+" });
        var r = await Run(def, ("name", "ab1"));
        r.Violation!.Code.ShouldBe("invalid-input");
        File.Exists(marker + "ab1").ShouldBeFalse();
        Directory.GetFiles(_dir).ShouldBeEmpty();
    }

    [Fact]
    public async Task ValidInputDoesSpawn()
    {
        var marker = Path.Combine(_dir, "marker");
        var def = Def(["marker", marker + "{name}"], new() { ["name"] = "[a-z]+" });
        (await Run(def, ("name", "ab"))).IsOk.ShouldBeTrue();
        File.Exists(marker + "ab").ShouldBeTrue();
    }

    [Fact]
    public async Task PatternMustFullMatch()
    {
        var def = Def(["echo", "{v}"], new() { ["v"] = "[a-z]+" }, json: true);
        (await Run(def, ("v", "abc1"))).Violation!.Code.ShouldBe("invalid-input");
        (await Run(def, ("v", "1abc"))).Violation!.Code.ShouldBe("invalid-input");
        (await Run(def, ("v", "abc"))).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task AlternationPatternIsStillAnchored()
    {
        var def = Def(["echo", "{v}"], new() { ["v"] = "a|b" }, json: true);
        (await Run(def, ("v", "ab"))).Violation!.Code.ShouldBe("invalid-input");
    }

    [Fact]
    public async Task MissingInputIsInvalid()
    {
        var def = Def(["echo", "{v}"], new() { ["v"] = ".*" }, json: true);
        (await Run(def)).Violation!.Code.ShouldBe("invalid-input");
    }

    [Fact]
    public async Task CatastrophicPatternTimesOutAsInvalidInput()
    {
        var def = Def(["echo", "{v}"], new() { ["v"] = "(a+)+$" }, json: true);
        var r = await Run(def, ("v", new string('a', 60) + "!"));
        r.Violation!.Code.ShouldBe("invalid-input");
    }

    [Fact]
    public async Task ShellMetacharactersAreLiteral()
    {
        const string nasty = "a; b & c | d $(x) `y` > z \"q\" 'r' %PATH% *";
        var def = Def(["echo", "{v}"], new() { ["v"] = ".*" }, json: true);
        var r = await Run(def, ("v", nasty));
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        ((IReadOnlyList<object?>)r.Value!.Value!).ShouldBe([nasty]);
    }

    [Fact]
    public async Task OkExitCodeIsSuccess()
    {
        var r = await Run(Def(["exit", "1"], ok: [0, 1]));
        r.IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task OtherExitCodeFailsWithCode()
    {
        var r = await Run(Def(["exit", "3"], ok: [0, 1]));
        r.Violation!.Code.ShouldBe("command-failed");
        r.Violation.Message.ShouldContain("3");
    }

    [Fact]
    public async Task NoJsonYieldsTrimmedText()
    {
        var r = await Run(Def(["print", "  hello \n"]));
        r.Value!.Value.ShouldBe("hello");
    }

    [Fact]
    public async Task JsonObjectMapsToDictionaryWithTypedValues()
    {
        var r = await Run(Def(["print", """{"i":3,"d":1.5,"s":"x","t":true,"f":false,"n":null,"a":[1,"b"],"o":{"k":2}}"""], json: true));
        var o = (IReadOnlyDictionary<string, object?>)r.Value!.Value!;
        o["i"].ShouldBe(3L);
        o["d"].ShouldBe(1.5);
        o["s"].ShouldBe("x");
        o["t"].ShouldBe(true);
        o["f"].ShouldBe(false);
        o["n"].ShouldBeNull();
        ((IReadOnlyList<object?>)o["a"]!).ShouldBe([1L, "b"]);
        ((IReadOnlyDictionary<string, object?>)o["o"]!)["k"].ShouldBe(2L);
    }

    [Theory]
    [InlineData("[1,2.5]", typeof(IReadOnlyList<object?>))]
    [InlineData("7", typeof(long))]
    [InlineData("7.25", typeof(double))]
    [InlineData("\"s\"", typeof(string))]
    [InlineData("true", typeof(bool))]
    public async Task JsonScalarsAndArraysMap(string json, Type type)
    {
        var r = await Run(Def(["print", json], json: true));
        r.Value!.Value.ShouldBeAssignableTo(type);
    }

    [Fact]
    public async Task JsonNullMapsToNull()
    {
        var r = await Run(Def(["print", "null"], json: true));
        r.IsOk.ShouldBeTrue();
        r.Value!.Value.ShouldBeNull();
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("")]
    [InlineData("1 2")]
    public async Task MalformedJsonIsInvalidOutput(string text)
    {
        var r = await Run(Def(["print", text], json: true));
        r.Violation!.Code.ShouldBe("invalid-output");
    }

    [Fact]
    public async Task OversizedStdoutIsRejectedAndChildKilled()
    {
        var pidFile = Path.Combine(_dir, "flood.pid");
        var r = await Run(Def(["flood", pidFile], max: 1024, timeout: TimeSpan.FromSeconds(20)));
        r.Violation!.Code.ShouldBe("output-too-large");
        var pid = int.Parse(await ReadWhenExists(pidFile));
        (await Gone(pid)).ShouldBeTrue("flooding child still running");
    }

    [Fact]
    public async Task TimeoutKillsWholeProcessTree()
    {
        var pidFile = Path.Combine(_dir, "tree.pid");
        var reg = Reg(Def(["grandchild", pidFile], timeout: TimeSpan.FromSeconds(15)));
        var sw = Stopwatch.StartNew();
        var r = await reg.Invoke("probe", Ctx(), CancellationToken.None);
        sw.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(45));
        r.Violation!.Code.ShouldBe("command-timeout");

        var pids = (await ReadWhenExists(pidFile)).Split(' ').Select(int.Parse).ToArray();
        pids.Length.ShouldBe(2);
        foreach (var pid in pids) (await Gone(pid)).ShouldBeTrue($"pid {pid} survived");
    }

    [Fact]
    public async Task CallerCancellationPropagatesAndKillsChild()
    {
        var pidFile = Path.Combine(_dir, "cancel.pid");
        using var cts = new CancellationTokenSource();
        var reg = Reg(Def(["sleep", "600000", pidFile], timeout: TimeSpan.FromMinutes(5)));
        var call = reg.Invoke("probe", Ctx(), cts.Token);
        var pid = int.Parse(await ReadWhenExists(pidFile));
        await cts.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(call);
        (await Gone(pid)).ShouldBeTrue();
    }

    [Fact]
    public async Task OnlyAllowedEnvReachesChild()
    {
        Environment.SetEnvironmentVariable("PROBE_SECRET", "s3cret");
        Environment.SetEnvironmentVariable("PROBE_ALLOWED", "yes");
        try
        {
            var allow = RuntimeEnv.Append("PROBE_ALLOWED").ToArray();
            var r = await Run(Def(["env"], json: true, env: allow));
            var env = (IReadOnlyDictionary<string, object?>)r.Value!.Value!;
            env["PROBE_ALLOWED"].ShouldBe("yes");
            env.ContainsKey("PROBE_SECRET").ShouldBeFalse();
            // macOS adds __CF_USER_TEXT_ENCODING to every process it launches; the caller did not pass it.
            env.Keys.Where(k => !(OperatingSystem.IsMacOS() && k == "__CF_USER_TEXT_ENCODING")).ShouldAllBe(k => allow.Contains(k, StringComparer.OrdinalIgnoreCase));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PROBE_SECRET", null);
            Environment.SetEnvironmentVariable("PROBE_ALLOWED", null);
        }
    }

    [Fact]
    public async Task StderrIsSeparateFromStdoutJson()
    {
        var r = await Run(Def(["stderr", "warning: noisy", """{"ok":true}"""], json: true));
        ((IReadOnlyDictionary<string, object?>)r.Value!.Value!)["ok"].ShouldBe(true);
    }

    [Fact]
    public async Task StderrIsReportedOnFailure()
    {
        var r = await Run(Def(["stderr", "boom detail", "{}", "2"]));
        r.Violation!.Code.ShouldBe("command-failed");
        r.Violation.Message.ShouldContain("boom detail");
    }

    [Fact]
    public async Task StdoutIsReportedOnFailure()
    {
        var r = await Run(Def(["stderr", "", "merge conflict in a.cs", "1"]));
        r.Violation!.Code.ShouldBe("command-failed");
        r.Violation.Message.ShouldContain("merge conflict in a.cs");
    }

    [Fact]
    public async Task FailureOutputIsBoundedToItsTail()
    {
        var r = await Run(Def(["stderr", "", new string('x', 5000) + "THE-END", "1"]));
        r.Violation!.Message.ShouldContain("THE-END");
        r.Violation.Message.Length.ShouldBeLessThan(2500);
    }

    [Fact]
    public async Task FailureTailDoesNotSplitASurrogatePair()
    {
        // 1025 chars led by a surrogate pair: the 1024-char cut lands between its two halves.
        var r = await Run(Def(["stderr", "", "😀" + new string('x', 1021) + "yz", "1"]));

        var message = r.Violation!.Message;
        message.ShouldEndWith("yz");
        message.ShouldNotContain("�");
        for (var i = 0; i < message.Length; i++)
            if (char.IsLowSurrogate(message[i])) char.IsHighSurrogate(message[i - 1]).ShouldBeTrue();
    }

    [Theory]
    [InlineData("ok", true)]
    [InlineData("nope", false)]
    public async Task ExpectOutputAppliesToADirectlyDefinedCommand(string stdout, bool ok)
    {
        var r = await Run(Def(["print", stdout]) with { ExpectOutput = "ok" });

        r.IsOk.ShouldBe(ok, r.Violation?.Message);
        r.Violation?.Code.ShouldBe("command-failed");
    }

    [Theory]
    [InlineData("LOST B", false)]
    [InlineData("fine", true)]
    public async Task RejectOutputAppliesToADirectlyDefinedCommand(string stdout, bool ok)
    {
        var r = await Run(Def(["print", stdout]) with { RejectOutput = new OutputRejection("LOST", "gone.") });

        r.IsOk.ShouldBe(ok, r.Violation?.Message);
        r.Violation?.Code.ShouldBe("command-failed");
    }

    [Fact]
    public async Task MissingExecutableIsSpawnFailed()
    {
        var def = Def(["x"]) with { Executable = Path.Combine(_dir, "nope") };
        (await Run(def)).Violation!.Code.ShouldBe("spawn-failed");
    }
}
