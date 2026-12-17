using Shouldly;
namespace AgentWorkflow.Stores.Tests;

public class ObsidianCliRunnerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("obsrunner").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static void WindowsOnly() => Assert.SkipUnless(OperatingSystem.IsWindows(), "stub is a .cmd");

    private string Stub(params string[] lines)
    {
        var path = Path.Combine(_dir, $"stub{Guid.NewGuid():N}.cmd");
        File.WriteAllText(path, "@echo off\r\n" + string.Join("\r\n", lines) + "\r\n");
        return path;
    }

    private static ObsidianCliRunner Runner(string command, TimeSpan? timeout = null) =>
        new(new ObsidianStoreOptions(Command: command), timeout);

    [Fact] public void ParseSuccess() => ObsidianCliRunner.Parse("=> 2\n").Value.ShouldBe("2");

    [Fact]
    public void ParseQuotesKept() =>
        ObsidianCliRunner.Parse("=> say \"hi\" 'x'\n").Value.ShouldBe("say \"hi\" 'x'");

    [Fact]
    public void ParseMultiLine() =>
        ObsidianCliRunner.Parse("=> a\nb\n c\n").Value.ShouldBe("a\nb\n c");

    [Fact]
    public void ParseError()
    {
        var o = ObsidianCliRunner.Parse("Error: File already exists.\n");
        o.Violation!.Code.ShouldBe("obsidian-error");
        o.Violation.Message.ShouldBe("File already exists.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("  \r\n")]
    public void ParseEmpty(string s) => ObsidianCliRunner.Parse(s).Violation!.Code.ShouldBe("obsidian-no-output");

    [Fact] public void ParseLeadingBlankLine() => ObsidianCliRunner.Parse("\r\n=> 2\n").Value.ShouldBe("2");

    [Fact] public void ParseCrlf() => ObsidianCliRunner.Parse("=> a\r\nb\r\n").Value.ShouldBe("a\r\nb");

    [Fact]
    public void ParseUnexpected()
    {
        var o = ObsidianCliRunner.Parse("whatever\n");
        o.Violation!.Code.ShouldBe("obsidian-error");
        o.Violation.Message.ShouldBe("whatever");
    }

    [Fact] public void ParseEmptyValue() => ObsidianCliRunner.Parse("=> \n").Value.ShouldBe("");

    [Fact]
    public void ParseBannerRejected()
    {
        var o = ObsidianCliRunner.Parse("Loading...\n=> 2\n");
        o.Violation!.Code.ShouldBe("obsidian-error");
    }

    // The CLI mishandles concurrent evals, so the runner runs one at a time: the stub prints OVERLAP if another call is still inside it.
    [Fact]
    public async Task ParallelEvalsRunOneAtATime()
    {
        WindowsOnly();
        var busy = Path.Combine(_dir, "busy");
        var command = Stub($"if exist \"{busy}\" (echo OVERLAP & exit /b)", $"type nul > \"{busy}\"", "ping -n 2 127.0.0.1 >nul", $"del \"{busy}\"", "echo =^> ok");
        var runner = new ObsidianCliRunner(new ObsidianStoreOptions(Command: command, Vault: $"gate-test-{Guid.NewGuid():N}"), TimeSpan.FromSeconds(30))
        {
            Resolver = _ => new ResolvedCommand(command, ExeOnly: false),
        };

        var calls = Enumerable.Range(0, 6).Select(_ => runner.Eval("1", TestContext.Current.CancellationToken)).ToArray();
        var outcomes = await Task.WhenAll(calls);

        outcomes.Select(o => o.IsOk ? o.Value : o.Violation!.Message).ShouldAllBe(v => v == "ok");
    }

    [Fact]
    public async Task CancelledWhileWaitingForTheGate()
    {
        WindowsOnly();
        var command = Stub("ping -n 3 127.0.0.1 >nul", "echo =^> ok");
        var vault = $"gate-test-{Guid.NewGuid():N}";
        var runner = new ObsidianCliRunner(new ObsidianStoreOptions(Command: command, Vault: vault), TimeSpan.FromSeconds(30))
        {
            Resolver = _ => new ResolvedCommand(command, ExeOnly: false),
        };

        var first = runner.Eval("1", TestContext.Current.CancellationToken);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var second = runner.Eval("1", cts.Token);
        cts.CancelAfter(300);
        var secondResult = await second;
        var firstResult = await first;

        secondResult.Violation!.Message.ShouldContain("cancelled");
        firstResult.Value.ShouldBe("ok");
    }

    [Fact]
    public async Task StartFailure()
    {
        var o = await Runner(Path.Combine(_dir, "nope-does-not-exist")).Eval("1", TestContext.Current.CancellationToken);
        o.Violation!.Code.ShouldBe("obsidian-unavailable");
    }

    [Fact]
    public async Task StubSuccess()
    {
        WindowsOnly();
        var o = await Runner(Stub("echo =^> 42")).Eval("1+1", TestContext.Current.CancellationToken);
        o.Value.ShouldBe("42");
    }

    [Fact]
    public async Task StubReceivesCodeAsOneArgument()
    {
        WindowsOnly();
        var o = await Runner(Stub("echo =^> %~1 %~2")).Eval("a b", TestContext.Current.CancellationToken);
        o.Value.ShouldBe("eval code=a b");
    }

    [Fact]
    public async Task VaultSetPassesVaultArgumentFirst()
    {
        WindowsOnly();
        var runner = new ObsidianCliRunner(new ObsidianStoreOptions(Command: Stub("echo =^> %*"), Vault: "Scratch"));
        var o = await runner.Eval("x", TestContext.Current.CancellationToken);
        o.Value.ShouldBe("vault=Scratch eval code=x");
    }

    [Fact]
    public async Task EachCallReportsItsGateWait()
    {
        WindowsOnly();
        var waits = new List<TimeSpan>();
        var runner = new ObsidianCliRunner(new ObsidianStoreOptions(Command: Stub("echo =^> 1"), Vault: $"wait-{Guid.NewGuid():N}")) { OnGateWait = waits.Add };
        await runner.Eval("x", TestContext.Current.CancellationToken);
        await runner.Eval("y", TestContext.Current.CancellationToken);
        waits.Count.ShouldBe(2);
        waits.ShouldAllBe(w => w >= TimeSpan.Zero);
    }

    [Fact]
    public async Task VaultUnsetPassesNoVaultArgument()
    {
        WindowsOnly();
        var o = await Runner(Stub("echo =^> %*")).Eval("x", TestContext.Current.CancellationToken);
        o.Value.ShouldBe("eval code=x");
    }

    [Fact]
    public async Task StubErrorIgnoresExitCode()
    {
        WindowsOnly();
        var o = await Runner(Stub("echo Error: boom", "exit /b 0")).Eval("x", TestContext.Current.CancellationToken);
        o.Violation!.Code.ShouldBe("obsidian-error");
        o.Violation.Message.ShouldBe("boom");
    }

    [Fact]
    public async Task StubNoOutput()
    {
        WindowsOnly();
        var o = await Runner(Stub("rem nothing")).Eval("x", TestContext.Current.CancellationToken);
        o.Violation!.Code.ShouldBe("obsidian-no-output");
    }

    [Fact]
    public async Task Timeout()
    {
        WindowsOnly();
        var o = await Runner(Stub("ping -n 30 127.0.0.1 >nul"), TimeSpan.FromMilliseconds(500)).Eval("x", TestContext.Current.CancellationToken);
        o.Violation!.Code.ShouldBe("obsidian-unavailable");
    }

    [Fact]
    public async Task TimeoutComesFromOptions()
    {
        WindowsOnly();
        var runner = new ObsidianCliRunner(new ObsidianStoreOptions(Command: Stub("ping -n 30 127.0.0.1 >nul"), TimeoutSeconds: 1));
        var o = await runner.Eval("x", TestContext.Current.CancellationToken);
        o.Violation!.Code.ShouldBe("obsidian-unavailable");
        o.Violation.Message.ShouldBe($"timed out after {TimeSpan.FromSeconds(1)}");
    }

    [Fact]
    public async Task ChildStdinIsClosed()
    {
        WindowsOnly();
        // `set /p` blocks on an open stdin; the runner closing it lets the stub reach the echo.
        var runner = Runner(Stub("set /p x=", "echo =^> done"), TimeSpan.FromSeconds(20));
        var o = await runner.Eval("x", TestContext.Current.CancellationToken);
        o.Value.ShouldBe("done");
    }

    [Fact]
    public async Task ExeOnlyBlankOutputNamesTheConsoleCli()
    {
        WindowsOnly();
        var runner = new ObsidianCliRunner(new ObsidianStoreOptions(Command: "obsidian"))
        {
            Resolver = _ => new ResolvedCommand(Stub("rem nothing"), ExeOnly: true),
        };
        var o = await runner.Eval("x", TestContext.Current.CancellationToken);
        o.Violation!.Code.ShouldBe("obsidian-no-output");
        o.Violation.Message.ShouldContain("Obsidian.com");
        o.Violation.Message.ShouldContain("Command line interface");
    }

    [Fact]
    public async Task BlankOutputWithConsoleCliKeepsPlainMessage()
    {
        WindowsOnly();
        var runner = new ObsidianCliRunner(new ObsidianStoreOptions(Command: "obsidian"))
        {
            Resolver = _ => new ResolvedCommand(Stub("rem nothing"), ExeOnly: false),
        };
        var o = await runner.Eval("x", TestContext.Current.CancellationToken);
        o.Violation!.Message.ShouldBe("obsidian eval printed nothing");
    }

    [Fact]
    public async Task Cancellation()
    {
        WindowsOnly();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromMilliseconds(500));
        var o = await Runner(Stub("ping -n 30 127.0.0.1 >nul")).Eval("x", cts.Token);
        o.Violation!.Code.ShouldBe("obsidian-unavailable");
    }

    [Fact]
    public async Task TraceEvalDirCapturesTheExactCode()
    {
        var trace = Path.Combine(_dir, "trace");
        var runner = new ObsidianCliRunner(new ObsidianStoreOptions(Command: Path.Combine(_dir, "nope"), TraceEvalDir: trace));
        const string code = "a \"b\" \\n \u00e9";
        await runner.Eval(code, TestContext.Current.CancellationToken);
        File.ReadAllText(Directory.GetFiles(trace).ShouldHaveSingleItem()).ShouldBe(code);
    }

    [Fact]
    public async Task NoTraceByDefault()
    {
        await Runner(Path.Combine(_dir, "nope")).Eval("x", TestContext.Current.CancellationToken);
        Directory.GetDirectories(_dir).ShouldBeEmpty();
    }

    private static string[] TempEvalFiles() =>
        Directory.GetFiles(Path.GetTempPath(), "aw-eval-*.js").Select(f => f + "|" + File.GetLastWriteTimeUtc(f).Ticks).Order().ToArray();

    private ObsidianCliRunner RunnerIn(string command, string scriptDir) =>
        new(new ObsidianStoreOptions(Command: command, ScriptDir: scriptDir), TimeSpan.FromSeconds(30));

    // The runner uses its own ScriptDir: stray aw-eval files elsewhere (the shared temp dir included) are neither read nor changed.
    [Fact]
    public async Task LongCodeReachesTheCliAsShortLoaderOverAFile()
    {
        WindowsOnly();
        var scripts = Path.Combine(_dir, "scripts");
        var decoys = Directory.CreateDirectory(Path.Combine(_dir, "decoys")).FullName;
        var decoyTexts = Enumerable.Range(0, 3).ToDictionary(i => Path.Combine(decoys, $"aw-eval-{i}.js"), i => $"decoy {i}");
        foreach (var (file, text) in decoyTexts) File.WriteAllText(file, text);
        var seen = Path.Combine(_dir, "seen.js");
        var code = "/*" + new string('x', ObsidianCliRunner.InlineLimit + 500) + "*/1";
        var stub = Stub("echo =^> %*", "copy /b \"" + scripts + Path.DirectorySeparatorChar + "aw-eval-*.js\" \"" + seen + "\" >nul");
        var tempBefore = TempEvalFiles();

        var o = await RunnerIn(stub, scripts).Eval(code, TestContext.Current.CancellationToken);

        o.Value!.Length.ShouldBeLessThan(ObsidianCliRunner.InlineLimit);
        o.Value.ShouldContain("readFileSync");
        o.Value.ShouldContain(scripts.Replace(Path.DirectorySeparatorChar, '/'));
        File.ReadAllText(seen).ShouldBe(code);
        Directory.GetFiles(scripts).ShouldBeEmpty();
        decoyTexts.ToDictionary(d => d.Key, d => File.ReadAllText(d.Key)).ShouldBe(decoyTexts);
        TempEvalFiles().ShouldBe(tempBefore);
    }

    [Fact]
    public async Task First_long_eval_sweeps_old_loader_files_once()
    {
        WindowsOnly();
        var scripts = Directory.CreateDirectory(Path.Combine(_dir, "scripts")).FullName;
        string Seed(string name, TimeSpan age)
        {
            var path = Path.Combine(scripts, name);
            File.WriteAllText(path, "old");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
            return path;
        }

        var oldEval = Seed("aw-eval-old.js", TimeSpan.FromHours(2));
        var lockedOld = Seed("aw-eval-locked.js", TimeSpan.FromHours(2));
        var freshEval = Seed("aw-eval-fresh.js", TimeSpan.FromMinutes(10));
        var other = Seed("other.js", TimeSpan.FromHours(2));
        var deadTemp = Seed("aw-eval-dead.js.0123.tmp", TimeSpan.FromHours(2));
        var runner = RunnerIn(Stub("echo =^> ok"), scripts);
        var code = new string('x', ObsidianCliRunner.InlineLimit + 1);

        using (new FileStream(lockedOld, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            (await runner.Eval(code, TestContext.Current.CancellationToken)).Value.ShouldBe("ok");
        }

        Directory.GetFiles(scripts).Order().ShouldBe(new[] { freshEval, lockedOld, other }.Order());
        File.Exists(oldEval).ShouldBeFalse();
        File.Exists(deadTemp).ShouldBeFalse();

        var later = Seed("aw-eval-later.js", TimeSpan.FromHours(3));
        await runner.Eval(code, TestContext.Current.CancellationToken);
        File.Exists(later).ShouldBeTrue();
    }

    [Fact]
    public async Task Missing_script_dir_is_created_and_left_empty()
    {
        WindowsOnly();
        var scripts = Path.Combine(_dir, "nested", "scripts");

        var o = await RunnerIn(Stub("echo =^> ok"), scripts).Eval(new string('x', ObsidianCliRunner.InlineLimit + 1), TestContext.Current.CancellationToken);

        o.Value.ShouldBe("ok");
        Directory.GetFileSystemEntries(scripts).ShouldBeEmpty();
    }

    [Fact]
    public async Task Unwritable_script_dir_is_an_unavailable_error_not_an_exception()
    {
        WindowsOnly();
        var blocker = Path.Combine(_dir, "blocker");
        File.WriteAllText(blocker, "a file where the folder should be");

        var o = await RunnerIn(Stub("echo =^> ok"), Path.Combine(blocker, "scripts")).Eval(new string('x', ObsidianCliRunner.InlineLimit + 1), TestContext.Current.CancellationToken);

        o.Violation!.Code.ShouldBe("obsidian-unavailable");
        o.Violation.Message.ShouldContain("cannot write the script file");
    }

    [Fact]
    public async Task Loader_file_is_removed_when_the_cli_times_out()
    {
        WindowsOnly();
        var scripts = Path.Combine(_dir, "scripts");
        var runner = new ObsidianCliRunner(new ObsidianStoreOptions(Command: Stub("ping -n 20 127.0.0.1 >nul"), ScriptDir: scripts), TimeSpan.FromMilliseconds(300));

        var o = await runner.Eval(new string('x', ObsidianCliRunner.InlineLimit + 1), TestContext.Current.CancellationToken);

        o.Violation!.Code.ShouldBe("obsidian-unavailable");
        Directory.GetFiles(scripts).ShouldBeEmpty();
    }

    [Fact]
    public void Script_dir_unset_resolves_to_the_private_profile_folder() =>
        ObsidianStoreModule.DefaultScriptDir.ShouldBe(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agentworkflow", "obsidian-eval"));

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task Script_dir_is_created_owner_only_on_unix()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "Unix file modes");
        var scripts = Path.Combine(_dir, "private", "scripts");

        await ScriptFiles.Write(scripts, "a.js", "x");

        File.GetUnixFileMode(scripts).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public async Task Failed_write_leaves_no_temp_file()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_dir, "w")).FullName;
        Directory.CreateDirectory(Path.Combine(dir, "taken.js"));

        await Should.ThrowAsync<Exception>(() => ScriptFiles.Write(dir, "taken.js", "x"));

        Directory.GetFiles(dir).ShouldBeEmpty();
    }

    [Fact]
    public async Task Live()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("OBSIDIAN_CLI_LIVE_FOLDER") is not null,
            "OBSIDIAN_CLI_LIVE_FOLDER not set");
        var o = await new ObsidianCliRunner(new ObsidianStoreOptions()).Eval("1+1", TestContext.Current.CancellationToken);
        o.Value.ShouldBe("2");
    }

    // Live loader round trip: a ~70 KiB note of non-ASCII, quotes, backticks, backslashes and CRLF is created in the live folder, read
    // back through the runner with a private ScriptDir, and removed. Only this one note is touched.
    [Fact]
    public async Task Live_long()
    {
        var folder = Environment.GetEnvironmentVariable("OBSIDIAN_CLI_LIVE_FOLDER");
        Assert.SkipUnless(folder is not null, "OBSIDIAN_CLI_LIVE_FOLDER not set");
        var ct = TestContext.Current.CancellationToken;
        var scripts = Path.Combine(_dir, "live-scripts");
        var replies = new List<string>();
        var options = new ObsidianStoreOptions(folder!, Vault: Environment.GetEnvironmentVariable("OBSIDIAN_CLI_LIVE_VAULT"), ScriptDir: scripts);
        var store = ObsidianStore.OverCli(new RecordingRunner(new ObsidianCliRunner(options), replies), options);
        var id = "AW-LIVE-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var unit = "é 中 \U0001F600 \"q\" `b` \\ \r\n ";
        var text = string.Concat(Enumerable.Repeat(unit, 70 * 1024 / System.Text.Encoding.UTF8.GetByteCount(unit)));
        var created = await store.Create(new ItemSnapshot(id, "new", new Dictionary<string, object?> { ["note"] = text }, 0), ct);
        try
        {
            created.IsOk.ShouldBeTrue(created.Violation?.Message);
            var read = await store.Get(id, ct);

            read!.Fields["note"].ShouldBe(text);
            replies.ShouldNotBeEmpty();
            replies.ShouldAllBe(r => r.All(c => c < 0x7f));
            Directory.GetFileSystemEntries(scripts).ShouldBeEmpty();
        }
        finally
        {
            if (created.IsOk) await store.Delete(id, created.Value!.Token, ct);
        }
    }

    private sealed class RecordingRunner(IObsidianRunner inner, List<string> replies) : IObsidianRunner
    {
        public async Task<Outcome<string>> Eval(string code, CancellationToken ct = default)
        {
            var o = await inner.Eval(code, ct);
            if (o.IsOk) replies.Add(o.Value!);
            return o;
        }
    }

    // Read-only, against a real folder of items: a filtered Find is one eval and returns inside the eval output window.
    [Fact]
    public async Task Live_filtered_find_is_one_eval()
    {
        var folder = Environment.GetEnvironmentVariable("OBSIDIAN_CLI_LIVE_FIND_FOLDER");
        Assert.SkipUnless(folder is not null, "OBSIDIAN_CLI_LIVE_FIND_FOLDER not set");
        var evals = 0;
        var runner = new CountingRunner(new ObsidianCliRunner(new ObsidianStoreOptions(Vault: Environment.GetEnvironmentVariable("OBSIDIAN_CLI_LIVE_VAULT"))), () => evals++);
        var store = ObsidianStore.OverCli(runner, new ObsidianStoreOptions(folder));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var none = await store.Find(new ItemFilter(["no-such-state"]), TestContext.Current.CancellationToken);
        var noneMs = clock.ElapsedMilliseconds;
        var some = await store.Find(new ItemFilter(["backlog"], new Dictionary<string, object?> { ["type"] = "story" }), TestContext.Current.CancellationToken);

        TestContext.Current.SendDiagnosticMessage($"none: {noneMs} ms; backlog stories: {some.Count} in {clock.ElapsedMilliseconds - noneMs} ms; evals {evals}");
        none.ShouldBeEmpty();
        evals.ShouldBe(1 + some.Count / 100 + 1);
    }

    private sealed class CountingRunner(IObsidianRunner inner, Action counted) : IObsidianRunner
    {
        public Task<Outcome<string>> Eval(string code, CancellationToken ct = default)
        {
            counted();
            return inner.Eval(code, ct);
        }
    }
}
