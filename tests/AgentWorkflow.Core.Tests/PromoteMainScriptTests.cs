using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// scripts/promote-main.ps1 against throwaway bare remotes under Path.GetTempPath(); never a real remote.
public sealed class PromoteMainScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aw-pm-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private static string RepoFile(params string[] parts)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var candidate = Path.Combine([d.FullName, .. parts]);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(string.Join('/', parts) + " not found above the test binary");
    }

    private static (int Exit, string Out, string Err) Run(string exe, string dir, IReadOnlyDictionary<string, string>? env, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment.Remove("GITHUB_OUTPUT");
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        var outputTask = p.StandardOutput.ReadToEndAsync();
        var errorTask = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return (p.ExitCode, outputTask.Result.Trim(), errorTask.Result.Trim());
    }

    private static string Git(string repo, params string[] args)
    {
        var result = Run("git", repo, null, args);
        result.Exit.ShouldBe(0, result.Err);
        return result.Out;
    }

    private sealed record Fixture(string Remote, string Work);

    // Bare remote and a clone; remote main = A (pushed).
    private Fixture MakeFixture(out string a)
    {
        Directory.CreateDirectory(_root);
        var remote = Path.Combine(_root, "remote.git");
        var work = Path.Combine(_root, "work");
        Git(_root, "init", "-q", "--bare", "-b", "main", remote);
        Git(_root, "clone", "-q", remote, work);
        Git(work, "config", "user.name", "aw-test");
        Git(work, "config", "user.email", "aw-test@example.invalid");
        Git(work, "config", "commit.gpgsign", "false");
        Git(work, "checkout", "-q", "-b", "main");
        a = Commit(work, "a.txt", "a", "A");
        Git(work, "push", "-q", "origin", "main");
        return new Fixture(remote, work);
    }

    private static string Commit(string repo, string path, string content, string message)
    {
        File.WriteAllText(Path.Combine(repo, path), content);
        Git(repo, "add", "-A");
        Git(repo, "commit", "-q", "-m", message);
        return Git(repo, "rev-parse", "HEAD");
    }

    private static string RemoteMain(Fixture f) => Git(f.Remote, "rev-parse", "refs/heads/main");

    private static string Short(Fixture f, string sha) => Git(f.Work, "rev-parse", "--short", sha);

    private static void SetHook(Fixture f, string body)
    {
        var hook = Path.Combine(f.Remote, "hooks", "pre-receive");
        File.WriteAllText(hook, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static (int Exit, string Out, string Err) Promote(Fixture f, string sha, IReadOnlyDictionary<string, string>? env = null, params string[] extra) =>
        Run("pwsh", f.Work, env, ["-NoProfile", "-NonInteractive", "-File", RepoFile("scripts", "promote-main.ps1"), "-Sha", sha, "-Repo", f.Work, .. extra]);

    private static string All((int Exit, string Out, string Err) r) => r.Out + "\n" + r.Err;

    // A is main on the remote; B child of A, local only.
    private Fixture WithChild(out string a, out string b)
    {
        var f = MakeFixture(out a);
        b = Commit(f.Work, "b.txt", "b", "B");
        return f;
    }

    [Fact]
    public void Equal_and_tagged_publishes_nothing()
    {
        var f = WithChild(out _, out var b);
        Git(f.Work, "push", "-q", "origin", "main");
        Git(f.Work, "tag", "v0.1.5", b);

        var r = Promote(f, b);

        r.Exit.ShouldBe(0, All(r));
        r.Out.ShouldBe("promoted=false publish=false");
        RemoteMain(f).ShouldBe(b);
    }

    [Fact]
    public void Equal_and_untagged_publishes()
    {
        var f = WithChild(out _, out var b);
        Git(f.Work, "push", "-q", "origin", "main");

        var r = Promote(f, b);

        r.Exit.ShouldBe(0, All(r));
        r.Out.ShouldBe("promoted=false publish=true");
        RemoteMain(f).ShouldBe(b);
    }

    [Fact]
    public void A_child_of_main_fast_forwards_main_with_no_new_commit()
    {
        var f = WithChild(out var a, out var b);

        var r = Promote(f, b);

        r.Exit.ShouldBe(0, All(r));
        r.Out.ShouldBe("promoted=true publish=true");
        RemoteMain(f).ShouldBe(b);
        Git(f.Remote, "rev-list", "--count", "refs/heads/main").ShouldBe("2");
        Git(f.Remote, "rev-list", "--parents", "-n1", "refs/heads/main").ShouldBe(b + " " + a);
    }

    [Fact]
    public void A_stale_run_refuses_and_main_stays()
    {
        var f = WithChild(out _, out var b1);
        var b2 = Commit(f.Work, "c.txt", "c", "B2");
        Git(f.Work, "push", "-q", "origin", "main");

        var r = Promote(f, b1);

        r.Exit.ShouldBe(1);
        r.Out.ShouldContain($"::error::stale run: main {Short(f, b2)} already contains {Short(f, b1)}; nothing promoted, main unchanged.");
        RemoteMain(f).ShouldBe(b2);
    }

    [Fact]
    public void Diverged_main_refuses_with_the_resync_hint()
    {
        var f = MakeFixture(out var a);
        Git(f.Work, "checkout", "-q", "-b", "side");
        var b = Commit(f.Work, "b.txt", "b", "B");
        Git(f.Work, "checkout", "-q", "main");
        var c = Commit(f.Work, "c.txt", "c", "C");
        Git(f.Work, "push", "-q", "origin", "main");

        var r = Promote(f, b);

        r.Exit.ShouldBe(1);
        r.Out.ShouldContain($"::error::main moved independently: main {Short(f, c)} is not an ancestor of {Short(f, b)}. Re-sync staging from main (docs/releasing.md#re-sync-staging).");
        RemoteMain(f).ShouldBe(c);
        a.ShouldNotBe(c);
    }

    [Theory]
    [InlineData("protected branch hook declined")]
    [InlineData("Required status check \"build-and-test (ubuntu-latest)\" is expected")]
    public void A_protection_refusal_is_named_and_echoed(string hookText)
    {
        var f = WithChild(out var a, out var b);
        SetHook(f, $"echo '{hookText}' >&2\nexit 1");

        var r = Promote(f, b);

        r.Exit.ShouldBe(1);
        r.Err.ShouldContain(hookText);
        r.Out.ShouldContain("::error::push to main refused: branch protection (docs/releasing.md#main-protection); main unchanged.");
        RemoteMain(f).ShouldBe(a);
    }

    [Fact]
    public void The_first_matching_cause_wins()
    {
        var f = WithChild(out var a, out var b);
        SetHook(f, "echo 'protected branch and workflow scope' >&2\nexit 1");

        var r = Promote(f, b);

        r.Exit.ShouldBe(1);
        r.Out.ShouldContain("branch protection (docs/releasing.md#main-protection)");
        r.Out.ShouldNotContain("Workflows: write");
        RemoteMain(f).ShouldBe(a);
    }

    [Fact]
    public void A_workflow_scope_refusal_names_the_missing_permission()
    {
        var f = WithChild(out var a, out var b);
        SetHook(f, "echo 'refusing to allow a Personal Access Token to create or update workflow .github/workflows/ci.yml without workflow scope' >&2\nexit 1");

        var r = Promote(f, b);

        r.Exit.ShouldBe(1);
        r.Out.ShouldContain("::error::push to main refused: PROMOTE_TOKEN lacks Workflows: write (docs/releasing.md#promote-token); main unchanged.");
        RemoteMain(f).ShouldBe(a);
    }

    [Theory]
    [InlineData("Authentication failed")]
    [InlineData("403")]
    [InlineData("Invalid username or token")]
    public void A_rejected_token_is_named(string hookText)
    {
        var f = WithChild(out var a, out var b);
        SetHook(f, $"echo '{hookText}' >&2\nexit 1");

        var r = Promote(f, b);

        r.Exit.ShouldBe(1);
        r.Out.ShouldContain("::error::push to main refused: PROMOTE_TOKEN rejected (docs/releasing.md#promote-token); main unchanged.");
        RemoteMain(f).ShouldBe(a);
    }

    [Fact]
    public void An_unrecognised_refusal_says_main_moved_during_promote()
    {
        var f = WithChild(out var a, out var b);
        SetHook(f, "echo 'something odd' >&2\nexit 1");

        var r = Promote(f, b);

        r.Exit.ShouldBe(1);
        r.Out.ShouldContain("::error::push to main refused: main moved during promote; re-run; main unchanged.");
        RemoteMain(f).ShouldBe(a);
    }

    [Fact]
    public void A_commit_sha_containing_403_is_not_read_as_a_rejected_token()
    {
        var f = MakeFixture(out var a);
        var b = CommitWithShaContaining(f, a, "403");
        SetHook(f, "echo 'something odd' >&2\nexit 1");

        var r = Promote(f, b);

        r.Exit.ShouldBe(1);
        r.Err.ShouldContain(b);
        r.Out.ShouldContain("::error::push to main refused: main moved during promote; re-run; main unchanged.");
        RemoteMain(f).ShouldBe(a);
    }

    // A child of parent whose sha holds the fragment: the commit message is varied until the object hash matches.
    private string CommitWithShaContaining(Fixture f, string parent, string fragment)
    {
        var tree = Git(f.Work, "rev-parse", parent + "^{tree}");
        const string who = "aw-test <aw-test@example.invalid> 1700000000 +0000";
        for (var n = 0; ; n++)
        {
            var body = $"tree {tree}\nparent {parent}\nauthor {who}\ncommitter {who}\n\nB{n}\n";
            var hash = SHA1.HashData(Encoding.ASCII.GetBytes($"commit {body.Length}\0{body}"));
            var sha = Convert.ToHexStringLower(hash);
            if (!sha.Contains(fragment, StringComparison.Ordinal)) continue;
            var file = Path.Combine(_root, "commit-body");
            File.WriteAllText(file, body);
            Git(f.Work, "hash-object", "-t", "commit", "-w", file).ShouldBe(sha);
            return sha;
        }
    }

    [Theory]
    [InlineData("abc1234")]
    [InlineData("0123456789abcdef0123456789abcdef012345678")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    [InlineData("")]
    public void A_malformed_sha_is_refused_before_any_git_call(string sha)
    {
        var f = WithChild(out var a, out _);
        var output = Path.Combine(_root, "gh-out");

        var r = Promote(f, sha, new Dictionary<string, string> { ["GITHUB_OUTPUT"] = output }, "-Remote", Path.Combine(_root, "nowhere"));

        r.Exit.ShouldBe(1);
        r.Err.ShouldContain("-Sha");
        r.Err.ShouldNotContain("fetch");
        File.Exists(output).ShouldBeFalse();
        RemoteMain(f).ShouldBe(a);
    }

    [Theory]
    [InlineData("-Sha:--force")]
    [InlineData("-Sha:-x")]
    [InlineData("-Remote:--force")]
    [InlineData("-Remote:-x")]
    [InlineData("-Branch:--force")]
    [InlineData("-Branch:-x")]
    [InlineData("-Repo:--force")]
    [InlineData("-Repo:-x")]
    public void A_parameter_value_starting_with_a_dash_is_refused(string arg)
    {
        var f = WithChild(out var a, out var b);
        var name = arg[..arg.IndexOf(':')];
        string[] args = name == "-Sha"
            ? ["-NoProfile", "-File", RepoFile("scripts", "promote-main.ps1"), arg, "-Repo", f.Work]
            : name == "-Repo"
                ? ["-NoProfile", "-File", RepoFile("scripts", "promote-main.ps1"), "-Sha", b, arg]
                : ["-NoProfile", "-File", RepoFile("scripts", "promote-main.ps1"), "-Sha", b, "-Repo", f.Work, arg];

        var r = Run("pwsh", f.Work, null, args);

        r.Exit.ShouldBe(1);
        r.Err.ShouldContain($"{name} value '{arg[(name.Length + 1)..]}' must not start with '-'");
        RemoteMain(f).ShouldBe(a);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("tree")]
    public void A_sha_that_is_not_a_local_commit_is_refused(string kind)
    {
        var f = WithChild(out var a, out _);
        var sha = kind == "missing" ? new string('a', 40) : Git(f.Work, "rev-parse", "HEAD^{tree}");

        var r = Promote(f, sha);

        r.Exit.ShouldBe(1);
        r.Err.ShouldContain("is not a commit");
        RemoteMain(f).ShouldBe(a);
    }

    [Fact]
    public void An_unreachable_remote_fails_the_fetch_and_writes_no_outputs()
    {
        var f = WithChild(out var a, out var b);
        var output = Path.Combine(_root, "gh-out");

        var r = Promote(f, b, new Dictionary<string, string> { ["GITHUB_OUTPUT"] = output }, "-Remote", Path.Combine(_root, "nowhere"));

        r.Exit.ShouldBe(1);
        r.Err.ShouldContain("fetch");
        File.Exists(output).ShouldBeFalse();
        RemoteMain(f).ShouldBe(a);
    }

    [Fact]
    public void The_script_never_forces_and_pushes_to_the_branch_ref()
    {
        var text = File.ReadAllText(RepoFile("scripts", "promote-main.ps1"));
        var code = string.Join('\n', text.Split('\n').Where(l => !l.TrimStart().StartsWith('#')));

        Regex.IsMatch(code, @"--force|--force-with-lease|(^|\s)-f(\s|$)|\+\S*refs/").ShouldBeFalse();
        code.ShouldContain("push $Remote \"${Sha}:refs/heads/$Branch\"");
    }

    [Fact]
    public void Tag_forms_decide_publish_on_an_equal_main()
    {
        var f = WithChild(out _, out var b);
        Git(f.Work, "push", "-q", "origin", "main");

        Git(f.Work, "tag", "-a", "-m", "release", "v0.1.6", b);
        Promote(f, b).Out.ShouldBe("promoted=false publish=false");
        Git(f.Work, "tag", "-d", "v0.1.6");

        Git(f.Work, "tag", "x1", b);
        Promote(f, b).Out.ShouldBe("promoted=false publish=true");
        Git(f.Work, "tag", "-d", "x1");

        var other = Commit(f.Work, "o.txt", "o", "other");
        Git(f.Work, "tag", "v0.1.7", other);
        Git(f.Work, "reset", "-q", "--hard", b);
        Promote(f, b).Out.ShouldBe("promoted=false publish=true");

        Git(f.Work, "push", "-q", "origin", "v0.1.7");
        Git(f.Work, "tag", "-d", "v0.1.7");
        Git(f.Work, "tag", "v0.1.8", b);
        Git(f.Work, "push", "-q", "origin", "v0.1.8");
        Git(f.Work, "tag", "-d", "v0.1.8");
        Promote(f, b).Out.ShouldBe("promoted=false publish=false");
    }

    [Fact]
    public void A_race_that_moves_main_during_the_push_is_reported_and_main_keeps_the_newer_sha()
    {
        var f = WithChild(out _, out var b);
        var d = Commit(f.Work, "d.txt", "d", "D after B");
        Git(f.Work, "branch", "other", d);
        Git(f.Work, "push", "-q", "origin", "other");
        Git(f.Work, "reset", "-q", "--hard", b);
        SetHook(f, $"unset GIT_QUARANTINE_PATH\ngit update-ref refs/heads/main {d}\necho 'rejected: non-fast-forward' >&2\nexit 1");

        var r = Promote(f, b);

        r.Exit.ShouldBe(1);
        r.Out.ShouldContain("::error::push to main refused: main moved during promote; re-run; main unchanged.");
        RemoteMain(f).ShouldBe(d);
    }

    [Fact]
    public void A_remote_without_main_is_refused_and_no_main_is_created()
    {
        var f = WithChild(out _, out var b);
        Git(f.Remote, "update-ref", "-d", "refs/heads/main");

        var r = Promote(f, b);

        r.Exit.ShouldBe(1);
        Run("git", f.Remote, null, "rev-parse", "--verify", "--quiet", "refs/heads/main").Exit.ShouldNotBe(0);
    }

    [Fact]
    public void Outputs_append_to_github_output_and_stdout_always_carries_them()
    {
        var f = WithChild(out _, out var b);
        var output = Path.Combine(_root, "gh-out");
        File.WriteAllText(output, "earlier=1\n");

        var withFile = Promote(f, b, new Dictionary<string, string> { ["GITHUB_OUTPUT"] = output });

        withFile.Exit.ShouldBe(0, All(withFile));
        File.ReadAllText(output).Replace("\r", "").ShouldBe("earlier=1\npromoted=true\npublish=true\n");
        withFile.Out.ShouldBe("promoted=true publish=true");

        var without = Promote(f, b);
        without.Out.ShouldBe("promoted=false publish=true");
        File.ReadAllText(output).Replace("\r", "").ShouldBe("earlier=1\npromoted=true\npublish=true\n");
    }
}
