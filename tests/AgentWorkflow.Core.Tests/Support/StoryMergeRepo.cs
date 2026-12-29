using System.Diagnostics;
using System.Text;
using Shouldly;

namespace AgentWorkflow.Core.Tests;

// A throwaway repository with a bare origin for the story merge scripts, and a stand-in for the suite command. The stand-in logs every run outside the
// repository (a start line with the files it saw, an end line) and then runs the body the test chose.
internal sealed class StoryMergeRepo : IDisposable
{
    public const string Story = "agents/worktrees/S-1";
    public const string Pass = "Write-Output 'total: 1'";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "aw-sm-" + Guid.NewGuid().ToString("N"));
    private readonly List<Process> _processes = [];

    public StoryMergeRepo()
    {
        Repo = Path.Combine(_root, "repo");
        Origin = Path.Combine(_root, "origin.git");
        Control = Path.Combine(_root, "control");
        Directory.CreateDirectory(Control);
        GitIn(_root, "init", "-q", "--bare", "-b", "main", Origin);
        GitIn(_root, "init", "-q", "-b", "main", Repo);
        foreach (var (key, value) in new[] { ("user.name", "aw-test"), ("user.email", "aw-test@example.invalid"), ("commit.gpgsign", "false"), ("core.autocrlf", "false") })
            Git("config", key, value);
        File.AppendAllText(Path.Combine(Repo, ".git", "info", "exclude"), "agents/\n");
        foreach (var name in new[] { "x.cs", "y.cs", "z.cs" }) Write(Repo, name, "base\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "init");
        Git("remote", "add", "origin", Origin);
        Git("push", "-q", "origin", "main");
        WriteStandIn();
        Suite(Pass);
    }

    public string Repo { get; }

    public string Origin { get; }

    public string Control { get; }

    public string WorktreeRoot => Path.Combine(Repo, "agents", "worktrees");

    public string LockFolder => Path.Combine(Repo, ".git", "aw-story-merge");

    public string Throwaway(string story = "S-1") => Path.Combine(WorktreeRoot, "mg-" + story);

    public static string ScriptPath(string name)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "scripts", name);
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException("scripts/" + name + " not found above the test binary");
    }

    public static string GitIn(string dir, params string[] args)
    {
        using var process = Start("git", dir, args);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        process.ExitCode.ShouldBe(0, $"git {string.Join(' ', args)}: {error.Result}{output.Result}");
        return output.Result.Trim();
    }

    public string Git(params string[] args) => GitIn(Repo, args);

    public static void Write(string dir, string path, string content)
    {
        var full = Path.Combine(dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    public void Branch(string name, string from = "main") => Git("branch", name, from);

    // Commits the files on the branch and returns to the branch that was checked out.
    public string Commit(string branch, params (string Path, string Content)[] files)
    {
        var current = Git("rev-parse", "--abbrev-ref", "HEAD");
        Git("checkout", "-q", branch);
        foreach (var (path, content) in files) Write(Repo, path, content);
        Git("add", "-A");
        Git("commit", "-q", "-m", "change on " + branch);
        var result = Tip(branch)!;
        Git("checkout", "-q", current);
        return result;
    }

    // A task branch cut from main with one commit.
    public string Task(string id, params (string Path, string Content)[] files)
    {
        Branch("task/" + id);
        return Commit("task/" + id, files);
    }

    public string? Tip(string branch) =>
        Git("for-each-ref", "--format=%(objectname)", "refs/heads/" + branch) is { Length: > 0 } tip ? tip : null;

    public bool Contains(string branch, string commit) => Git("branch", "--list", "--contains", commit, branch).Length > 0;

    // A git hook of the repository, a POSIX shell script; its worktrees share it.
    public void Hook(string name, string body)
    {
        var path = Path.Combine(Repo, ".git", "hooks", name);
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    // Has rerere remember `resolved` as the answer to the conflict between the two branches, and apply it to the index by itself.
    public void RecordResolution(string ours, string theirs, string file, string resolved)
    {
        Git("config", "rerere.enabled", "true");
        Git("config", "rerere.autoupdate", "true");
        var current = Git("rev-parse", "--abbrev-ref", "HEAD");
        Git("checkout", "-q", "--detach", ours);
        using (var merge = Start("git", Repo, ["merge", "--no-ff", theirs]))
        {
            merge.StandardOutput.ReadToEnd();
            merge.WaitForExit();
            merge.ExitCode.ShouldNotBe(0);
        }

        Write(Repo, file, resolved);
        Git("commit", "-q", "-a", "-m", "resolution");
        Git("checkout", "-q", current);
    }

    // The body of the stand-in suite, run in the checkout under test.
    public void Suite(string body) => File.WriteAllText(Path.Combine(Control, "body.ps1"), body, new UTF8Encoding(true));

    // The first run signals `running` and waits for Release(); later runs go straight on. `after` then runs in every run.
    public void SuiteBlocksFirstRun(string after = Pass) => Suite($$"""
        if (-not (Test-Path '{{Signal("running")}}')) {
            $null = New-Item -ItemType File '{{Signal("running")}}'
            while (-not (Test-Path '{{Signal("go")}}')) { Start-Sleep -Milliseconds 50 }
        }
        {{after}}
        """);

    public void Release() => File.WriteAllText(Signal("go"), "");

    public void WaitForSuite(Run run)
    {
        var limit = Stopwatch.StartNew();
        while (!File.Exists(Signal("running")))
        {
            run.HasExited.ShouldBeFalse("the script ended before its suite ran");
            limit.Elapsed.ShouldBeLessThan(TimeSpan.FromMinutes(2));
            Thread.Sleep(50);
        }
    }

    public IReadOnlyList<string> SuiteLog => File.Exists(Signal("log")) ? ReadShared(Signal("log")) : [];

    // The stand-in may be appending while a test waits on the log, so the reader must let the writer in.
    private static string[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var result = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();
        return result;
    }

    // One entry per suite run: the file names at the root of the checkout it saw.
    public IReadOnlyList<string[]> SuiteRuns => SuiteLog.Where(l => l.StartsWith("start|", StringComparison.Ordinal)).Select(l => l[6..].Split('/')).ToList();

    internal string SuiteCommand => Path.Combine(Control, OperatingSystem.IsWindows() ? "suite.cmd" : "suite");

    public Run StartMerge(string task, string story = Story, string @base = "main", string? worktreeRoot = null, params string[] extra) =>
        StartScript("merge-task.ps1",
            ["-Repo", Repo, "-Task", task, "-Story", story, "-Base", @base, "-WorktreeRoot", worktreeRoot ?? WorktreeRoot, "-SuiteCommand", SuiteCommand, .. extra]);

    public string WorktreeOf(string id) => Path.Combine(WorktreeRoot, id);

    // The claim step of a task of story S-1; `deps` is the comma list the engine passes.
    public (int Exit, string Out, string Err) Prepare(
        string id, string deps = "", string? branch = null, string story = Story, string @base = "main", string? worktree = null, params string[] extra) =>
        StartScript("prepare-task-worktree.ps1",
            ["-Repo", Repo, "-Branch", branch ?? "task/" + id, "-Worktree", worktree ?? WorktreeOf(id), "-ParentBranch", "task/S-1",
                "-Story", story, "-Base", @base, "-Deps", deps, "-SuiteCommand", SuiteCommand, .. extra]).Wait();

    public (int Exit, string Out, string Err) Merge(string id, params string[] extra) => StartMerge("task/" + id, extra: extra).Wait();

    // The id of the commit a successful merge printed.
    public string Merged(string id, params string[] extra)
    {
        var (exit, output, error) = Merge(id, extra);
        exit.ShouldBe(0, error);
        return MergeCommit(output);
    }

    public static string MergeCommit(string output)
    {
        output.ShouldMatch("^\\{\"merge-commit\":\"[0-9a-f]{40}\"\\}$");
        return output[17..57];
    }

    public (int Exit, string Out, string Err) Refusal(string id) => StartScript("merge-refusal.ps1", ["-Repo", Repo, "-Task", "task/" + id]).Wait();

    public void Dispose()
    {
        foreach (var process in _processes)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.Dispose();
        }

        if (!Directory.Exists(_root)) return;
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private string Signal(string name) => Path.Combine(Control, name);

    private Run StartScript(string script, string[] args)
    {
        var process = Start("pwsh", _root, ["-NoProfile", "-NonInteractive", "-File", ScriptPath(script), .. args]);
        _processes.Add(process);
        return new Run(process);
    }

    private static Process Start(string exe, string dir, string[] args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi)!;
    }

    private void WriteStandIn()
    {
        File.WriteAllText(Path.Combine(Control, "suite.ps1"), $$"""
            $log = '{{Signal("log")}}'
            Add-Content -LiteralPath $log -Value ('start|' + ((Get-ChildItem -File -Name | Sort-Object) -join '/')) -Encoding utf8
            [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
            $global:LASTEXITCODE = 0
            & '{{Signal("body.ps1")}}'
            $code = $LASTEXITCODE
            Add-Content -LiteralPath $log -Value 'end'
            exit $code
            """, new UTF8Encoding(true));
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(Control, "suite.cmd"), "@pwsh -NoProfile -NonInteractive -File \"%~dp0suite.ps1\" %*\r\n");
            return;
        }

        var shim = Path.Combine(Control, "suite");
        File.WriteAllText(shim, "#!/bin/sh\nexec pwsh -NoProfile -NonInteractive -File \"$(dirname \"$0\")/suite.ps1\" \"$@\"\n");
        File.SetUnixFileMode(shim, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    // A running script. Standard error is read as it arrives so a test can wait for the lock announcement.
    internal sealed class Run
    {
        private readonly Process _process;
        private readonly StringBuilder _error = new();
        private readonly Task<string> _output;
        private readonly ManualResetEventSlim _waiting = new();

        public Run(Process process)
        {
            _process = process;
            _output = process.StandardOutput.ReadToEndAsync();
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                lock (_error) _error.AppendLine(e.Data);
                if (e.Data.StartsWith("waiting for ", StringComparison.Ordinal)) _waiting.Set();
            };
            process.BeginErrorReadLine();
        }

        public bool HasExited => _process.HasExited;

        public void WaitForLock() => _waiting.Wait(TimeSpan.FromMinutes(2)).ShouldBeTrue("the script never waited for the lock");

        public void Kill()
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit();
        }

        public (int Exit, string Out, string Err) Wait()
        {
            _process.WaitForExit(TimeSpan.FromMinutes(3)).ShouldBeTrue("the script did not end");
            _process.WaitForExit();
            lock (_error) return (_process.ExitCode, _output.Result, _error.ToString().Trim());
        }
    }
}
