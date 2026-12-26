using System.Diagnostics;
using System.Text.RegularExpressions;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// scripts/sync-public.ps1 against throwaway repos under Path.GetTempPath(); the repo path is always passed explicitly.
public sealed class SyncPublicScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aw-sp-" + Guid.NewGuid().ToString("N"));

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

    private static (int Exit, string Out, string Err) Run(string exe, string dir, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var outputTask = p.StandardOutput.ReadToEndAsync();
        var errorTask = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return (p.ExitCode, outputTask.Result.Trim(), errorTask.Result.Trim());
    }

    private static string Git(string repo, params string[] args)
    {
        var result = Run("git", repo, args);
        result.Exit.ShouldBe(0, result.Err);
        return result.Out;
    }

    // Repo with main and public-release both at one commit; returns that commit.
    private string MakeRepo(out string repo, string name = "repo")
    {
        repo = Path.Combine(_root, name);
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q", "-b", "main");
        Git(repo, "config", "user.name", "aw-test");
        Git(repo, "config", "user.email", "aw-test@example.invalid");
        Git(repo, "config", "commit.gpgsign", "false");
        var sha = Commit(repo, "readme.txt", "base", "initial release");
        Git(repo, "branch", "public-release");
        return sha;
    }

    private static string Commit(string repo, string path, string content, string message)
    {
        var full = Path.Combine(repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        Git(repo, "add", "-A", "-f");
        Git(repo, "commit", "-q", "-m", message);
        return Git(repo, "rev-parse", "HEAD");
    }

    private static (int Exit, string Out, string Err) Sync(string repo, params string[] args) =>
        Run("pwsh", repo, ["-NoProfile", "-NonInteractive", "-File", RepoFile("scripts", "sync-public.ps1"), "-Repo", repo, .. args]);

    private static string Rev(string repo, string rev) => Git(repo, "rev-parse", rev);

    private static string[] ObjectCounts(string repo) =>
        Git(repo, "count-objects", "-v").Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("count:") || l.StartsWith("in-pack:")).ToArray();

    [Fact]
    public void One_commit_with_the_source_tree_lands_on_the_target()
    {
        var baseSha = MakeRepo(out var repo);
        Commit(repo, "fix.txt", "1", "fix: one");
        var source = Commit(repo, "feat.txt", "2", "feat: two");
        var shortSource = Git(repo, "rev-parse", "--short", "main");

        var result = Sync(repo, "-Since", baseSha);

        result.Exit.ShouldBe(0, result.Out + result.Err);
        var x = Rev(repo, "public-release");
        Rev(repo, x + "^{tree}").ShouldBe(Rev(repo, "main^{tree}"));
        Git(repo, "rev-list", "--parents", "-n1", x).ShouldBe(x + " " + baseSha);
        Git(repo, "rev-list", "--count", "public-release").ShouldBe("2");
        Git(repo, "log", "-1", "--format=%s", x).ShouldBe("sync: publish " + shortSource);
        Git(repo, "log", "-1", "--format=%B", x).Split('\n').Select(l => l.TrimEnd('\r')).ShouldContain("Synced-From: " + source);
    }

    [Fact]
    public void A_sync_after_the_re_sync_merge_builds_on_the_merge_tip_and_keeps_the_ported_change()
    {
        var baseSha = MakeRepo(out var repo);
        Commit(repo, "one.txt", "1", "fix: one");
        Sync(repo, "-Since", baseSha).Exit.ShouldBe(0);
        var firstPublish = Rev(repo, "public-release");
        // A pull request lands on the public main: a commit that descends from the first publish only.
        Git(repo, "branch", "origin-main", firstPublish);
        Git(repo, "checkout", "-q", "origin-main");
        Commit(repo, "pr.txt", "pr", "fix: from the pull request");
        Git(repo, "checkout", "-q", "main");
        var secondSource = Commit(repo, "two.txt", "2", "feat: two");
        Sync(repo).Exit.ShouldBe(0);
        var diverged = Rev(repo, "public-release");

        // Documented recipe: merge on public-release itself, keep the sync point, port the change into main.
        var pub = Path.Combine(_root, "pub");
        Git(repo, "worktree", "add", "-q", pub, "public-release");
        Git(pub, "merge", "-q", "--no-ff", "-m", "merge: bring main into public-release", "-m", "Synced-From: " + secondSource, "origin-main");
        Git(repo, "worktree", "remove", pub);
        var merge = Rev(repo, "public-release");
        Commit(repo, "pr.txt", "pr", "fix: from the pull request");
        Commit(repo, "three.txt", "3", "feat: three");

        var result = Sync(repo);

        result.Exit.ShouldBe(0, result.Out + result.Err);
        var next = Rev(repo, "public-release");
        Git(repo, "rev-list", "--parents", "-n1", next).ShouldBe(next + " " + merge);
        Run("git", repo, "merge-base", "--is-ancestor", "origin-main", next).Exit.ShouldBe(0);
        Run("git", repo, "merge-base", "--is-ancestor", diverged, next).Exit.ShouldBe(0);
        Rev(repo, next + "^{tree}").ShouldBe(Rev(repo, "main^{tree}"));
        Git(repo, "show", next + ":pr.txt").ShouldBe("pr");
    }

    [Fact]
    public void The_body_lists_non_merge_subjects_since_the_last_sync_oldest_first()
    {
        var baseSha = MakeRepo(out var repo);
        Commit(repo, "one.txt", "1", "fix: before first sync");
        Sync(repo, "-Since", baseSha).Exit.ShouldBe(0);
        Git(repo, "checkout", "-q", "-b", "x");
        Commit(repo, "a.txt", "a", "fix: a");
        Git(repo, "checkout", "-q", "main");
        Git(repo, "merge", "-q", "--no-ff", "-m", "Merge branch x", "x");
        Commit(repo, "b.txt", "b", "feat: b");

        var result = Sync(repo);

        result.Exit.ShouldBe(0, result.Out + result.Err);
        var message = Git(repo, "log", "-1", "--format=%B", "public-release");
        var lines = message.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        lines.Skip(1).Where(l => l.Length > 0 && !l.StartsWith("Synced-From:")).ShouldBe(["fix: a", "feat: b"]);
    }

    [Fact]
    public void No_sync_point_fails_naming_since_and_writes_nothing()
    {
        MakeRepo(out var repo);
        Commit(repo, "fix.txt", "1", "fix: one");
        var before = Rev(repo, "public-release");

        var result = Sync(repo);

        result.Exit.ShouldNotBe(0);
        (result.Out + result.Err).ShouldContain("-Since");
        Rev(repo, "public-release").ShouldBe(before);
    }

    [Fact]
    public void Equal_trees_are_a_no_op()
    {
        var baseSha = MakeRepo(out var repo);
        Commit(repo, "fix.txt", "1", "fix: one");
        Sync(repo, "-Since", baseSha).Exit.ShouldBe(0);
        var before = Rev(repo, "public-release");

        var result = Sync(repo);

        result.Exit.ShouldBe(0, result.Out + result.Err);
        result.Out.ShouldContain("equal");
        Rev(repo, "public-release").ShouldBe(before);
    }

    [Theory]
    [InlineData(".env")]
    [InlineData("config/prod.env")]
    [InlineData("Config/PROD.ENV")]
    [InlineData("certs/dev.pfx")]
    [InlineData("a/b/id.key")]
    [InlineData("tls/cert.PEM")]
    [InlineData(".agentworkflow/local.env")]
    [InlineData("x/.agentworkflow/y.json")]
    [InlineData(".claude/settings.local.json")]
    [InlineData(".scratch/x.txt")]
    [InlineData(".scratch_readme")]
    [InlineData("a/.scratch-notes/b.md")]
    [InlineData("sub/.claude/settings.local.json")]
    [InlineData(".env.local")]
    [InlineData("app/.env.production")]
    [InlineData("keys/store.p12")]
    [InlineData("keys/store.PKCS12")]
    [InlineData("keys/app.jks")]
    [InlineData("home/id_rsa")]
    [InlineData("home/id_ed25519")]
    [InlineData("vault/pw.kdbx")]
    [InlineData(".npmrc")]
    [InlineData("home/.NETRC")]
    [InlineData("db/.pgpass")]
    [InlineData("cfg/credentials.json")]
    [InlineData("cfg/Secrets.JSON")]
    [InlineData("deploy/PROD.TFVARS")]
    [InlineData("infra/main.tfvars")]
    [InlineData("android/app.keystore")]
    [InlineData("home/.ssh/id_ecdsa")]
    [InlineData("home/id_dsa")]
    [InlineData("src/App/appsettings.Production.json")]
    [InlineData("appsettings.dev.json")]
    public void A_denylisted_path_refuses_and_names_the_path(string path)
    {
        var baseSha = MakeRepo(out var repo);
        Commit(repo, path, "secret", "feat: add");
        var before = Rev(repo, "public-release");

        var result = Sync(repo, "-Since", baseSha);

        result.Exit.ShouldNotBe(0);
        (result.Out + result.Err).ShouldContain(path);
        Rev(repo, "public-release").ShouldBe(before);
    }

    [Theory]
    [InlineData("samples/example.env")]
    [InlineData(".claude/settings.json")]
    [InlineData("src/keys.txt")]
    [InlineData("samples/.env.example")]
    [InlineData("src/App/appsettings.json")]
    [InlineData("docs/credentials.md")]
    [InlineData("docs/secrets.json.md")]
    public void An_allowed_path_syncs(string path)
    {
        var baseSha = MakeRepo(out var repo);
        Commit(repo, path, "ok", "feat: add");

        var result = Sync(repo, "-Since", baseSha);

        result.Exit.ShouldBe(0, result.Out + result.Err);
    }

    [Fact]
    public void A_target_with_no_trailer_whose_tree_equals_a_main_commit_accepts_that_commit_as_since()
    {
        MakeRepo(out var repo);
        var c = Commit(repo, "published.txt", "p", "feat: published");
        var tree = Rev(repo, c + "^{tree}");
        var root = Git(repo, "commit-tree", tree, "-m", "initial public release");
        Git(repo, "update-ref", "refs/heads/public-release", root);
        Commit(repo, "later.txt", "l", "feat: later");

        var found = Git(repo, "log", "main", "--format=%H %T").Split('\n')
            .Select(l => l.Trim().Split(' ')).Single(p => p[1] == Rev(repo, "public-release^{tree}"))[0];
        var result = Sync(repo, "-Since", found);

        found.ShouldBe(c);
        result.Exit.ShouldBe(0, result.Out + result.Err);
        Git(repo, "rev-list", "--parents", "-n1", "public-release").ShouldEndWith(" " + root);
        Rev(repo, "public-release^{tree}").ShouldBe(Rev(repo, "main^{tree}"));
    }

    [Fact]
    public void Every_offending_path_is_listed()
    {
        var baseSha = MakeRepo(out var repo);
        Commit(repo, "a/one.pem", "x", "feat: one");
        Commit(repo, "b/two.key", "x", "feat: two");

        var result = Sync(repo, "-Since", baseSha);

        result.Exit.ShouldNotBe(0);
        var text = result.Out + result.Err;
        text.ShouldContain("a/one.pem");
        text.ShouldContain("b/two.key");
    }

    [Fact]
    public void Source_history_stays_out_of_the_target_and_the_checkout_is_untouched()
    {
        var baseSha = MakeRepo(out var repo);
        Commit(repo, "fix.txt", "1", "fix: one");
        File.WriteAllText(Path.Combine(repo, "untracked.txt"), "u");
        var status = Git(repo, "status", "--porcelain");
        var branch = Git(repo, "branch", "--show-current");

        Sync(repo, "-Since", baseSha).Exit.ShouldBe(0);

        Run("git", repo, "merge-base", "--is-ancestor", "main", "public-release").Exit.ShouldBe(1);
        Git(repo, "status", "--porcelain").ShouldBe(status);
        Git(repo, "branch", "--show-current").ShouldBe(branch);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_target_checked_out_anywhere_refuses_naming_the_worktree(bool dirty)
    {
        var baseSha = MakeRepo(out var repo);
        Commit(repo, "fix.txt", "1", "fix: one");
        var pub = Path.Combine(_root, "pub");
        Git(repo, "worktree", "add", "-q", pub, "public-release");
        if (dirty) File.WriteAllText(Path.Combine(pub, "dirty.txt"), "d");
        var listed = Git(pub, "rev-parse", "--show-toplevel");
        var before = Rev(repo, "public-release");

        var result = Sync(repo, "-Since", baseSha);

        result.Exit.ShouldNotBe(0);
        (result.Out + result.Err).Replace('\\', '/').ShouldContain(listed.Replace('\\', '/'));
        Rev(repo, "public-release").ShouldBe(before);
    }

    [Fact]
    public void A_successful_sync_ends_with_the_push_command_and_does_not_push()
    {
        var baseSha = MakeRepo(out var repo);
        var remote = Path.Combine(_root, "remote.git");
        Git(_root, "init", "-q", "--bare", remote);
        Git(repo, "remote", "add", "origin", remote);
        Commit(repo, "fix.txt", "1", "fix: one");

        var result = Sync(repo, "-Since", baseSha);

        result.Exit.ShouldBe(0, result.Out + result.Err);
        result.Out.Split('\n').Last().Trim().ShouldBe("git push origin public-release:staging");
        Git(repo, "ls-remote", "origin").ShouldBeEmpty();
    }

    [Fact]
    public void The_release_doc_describes_publishing_to_the_public_repo()
    {
        var doc = File.ReadAllText(RepoFile("docs", "releasing.md"));

        doc.ShouldContain("Publishing to the public repo");
        doc.ShouldContain("sync-public.ps1");
        doc.ShouldContain("-Since");
        doc.ShouldContain("denylist");
        doc.ShouldContain("git push origin public-release:staging");
        doc.ShouldContain("before:");
        doc.ShouldContain("after:");
    }

    [Fact]
    public void A_refused_run_writes_no_object()
    {
        var baseSha = MakeRepo(out var repo);
        Commit(repo, "deep/er/secret.pem", "x", "feat: leak");
        var objects = ObjectCounts(repo);
        var before = Rev(repo, "public-release");

        Sync(repo, "-Since", baseSha).Exit.ShouldNotBe(0);

        ObjectCounts(repo).ShouldBe(objects);
        Rev(repo, "public-release").ShouldBe(before);
    }

    [Fact]
    public void A_sync_point_outside_the_source_history_refuses_naming_it()
    {
        MakeRepo(out var repo);
        Git(repo, "checkout", "-q", "-b", "side");
        var unrelated = Commit(repo, "side.txt", "s", "side work");
        Git(repo, "checkout", "-q", "main");
        Commit(repo, "fix.txt", "1", "fix: one");
        var before = Rev(repo, "public-release");

        var result = Sync(repo, "-Since", unrelated);

        result.Exit.ShouldNotBe(0);
        (result.Out + result.Err).ShouldContain(unrelated);
        Rev(repo, "public-release").ShouldBe(before);
    }

    private static string WithStdin(string repo, string input, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new System.Text.UTF8Encoding(false) };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardInput.Write(input);
        p.StandardInput.Close();
        var output = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        p.ExitCode.ShouldBe(0, p.StandardError.ReadToEnd());
        return output;
    }

    [Theory]
    [InlineData("dir\"q", "s.env")]
    [InlineData("dir\\b", "s.pem")]
    [InlineData("dir\tt", "s.key")]
    public void A_path_git_would_quote_still_hits_the_denylist(string dir, string file)
    {
        var baseSha = MakeRepo(out var repo);
        var blob = WithStdin(repo, "secret", "hash-object", "-w", "--stdin");
        var inner = WithStdin(repo, $"100644 blob {blob}\t{file}\0", "mktree", "-z");
        var root = WithStdin(repo, $"040000 tree {inner}\t{dir}\0", "mktree", "-z");
        var commit = Git(repo, "commit-tree", root, "-p", baseSha, "-m", "feat: quoted");
        Git(repo, "update-ref", "refs/heads/main", commit);
        var before = Rev(repo, "public-release");

        var result = Sync(repo, "-Since", baseSha);

        result.Exit.ShouldNotBe(0);
        (result.Out + result.Err).ShouldContain(file);
        Rev(repo, "public-release").ShouldBe(before);
    }

    private static string Slug(string heading) =>
        Regex.Replace(heading.Trim().ToLowerInvariant(), @"[^a-z0-9 \-]", "").Replace(' ', '-');

    // Text under the heading whose GitHub anchor is `anchor`, up to the next heading of the same or higher level.
    private static string Section(string doc, string anchor)
    {
        var lines = doc.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, l => l.StartsWith('#') && Slug(l.TrimStart('#')) == anchor);
        start.ShouldBeGreaterThanOrEqualTo(0, $"no heading for #{anchor}");
        var level = lines[start].TakeWhile(c => c == '#').Count();
        var body = lines.Skip(start + 1).TakeWhile(l => !(l.StartsWith('#') && l.TakeWhile(c => c == '#').Count() <= level));
        return string.Join('\n', body);
    }

    [Fact]
    public void The_sync_script_example_and_output_push_to_staging_never_main()
    {
        var script = File.ReadAllText(RepoFile("scripts", "sync-public.ps1"));

        script.ShouldContain("git push origin public-release:staging");
        script.ShouldContain("git push origin ${Target}:staging");
        script.ShouldNotContain("public-release:main");
        script.ShouldNotContain("${Target}:main");
    }

    [Fact]
    public void The_dev_setup_publishing_bullet_says_push_to_staging_and_links_main_protection()
    {
        var doc = File.ReadAllText(RepoFile("docs", "dev-setup.md"));

        doc.ShouldContain("staging");
        doc.ShouldContain("releasing.md#main-protection");
    }

    [Fact]
    public void The_release_doc_has_the_promotion_sections_and_the_rerun_rule()
    {
        var doc = File.ReadAllText(RepoFile("docs", "releasing.md"));

        foreach (var anchor in new[] { "re-sync-staging", "promote-token", "main-protection", "runs-queue" })
            Section(doc, anchor).Trim().ShouldNotBeEmpty(anchor);
        var resync = Section(doc, "re-sync-staging");
        resync.ShouldContain("worktree add");
        resync.ShouldContain("Synced-From:");
        resync.ShouldContain("into local `main`");
        resync.ShouldNotContain("switch -c");
        var reruns = Section(doc, "re-runs");
        reruns.ShouldContain("Re-run failed jobs");
        reruns.ShouldContain("after the tag");
        reruns.ShouldContain("publish=false");
    }

    [Fact]
    public void The_main_protection_section_lists_exactly_the_matrix_checks_and_the_manual_settings()
    {
        var ci = File.ReadAllText(RepoFile(".github", "workflows", "ci.yml"));
        var oses = Regex.Match(ci, @"os:\s*\[([^\]]+)\]").Groups[1].Value.Split(',', StringSplitOptions.TrimEntries);
        oses.Length.ShouldBe(3);
        var expected = oses.Select(o => $"build-and-test ({o})").Order().ToArray();
        var section = Section(File.ReadAllText(RepoFile("docs", "releasing.md")), "main-protection");

        var listed = Regex.Matches(section, @"`(build-and-test \([^)]+\))`").Select(m => m.Groups[1].Value).Distinct().Order().ToArray();

        listed.ShouldBe(expected);
        Regex.Matches(section, @"`promote`").Count.ShouldBe(1);
        section.ShouldContain("never");
        section.ShouldContain("Require a pull request");
        section.ShouldContain("bypass");
        section.ShouldContain("github-pages");
        section.ShouldContain("`staging`");
    }

    [Fact]
    public void Every_releasing_anchor_cited_by_the_promote_script_and_ci_resolves_to_a_heading()
    {
        var doc = File.ReadAllText(RepoFile("docs", "releasing.md"));
        var cited = new[] { RepoFile("scripts", "promote-main.ps1"), RepoFile(".github", "workflows", "ci.yml") }
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"docs/releasing\.md#([a-z0-9-]+)").Select(m => m.Groups[1].Value))
            .Distinct().ToArray();

        cited.ShouldNotBeEmpty();
        foreach (var anchor in cited) Section(doc, anchor).Trim().ShouldNotBeEmpty(anchor);
    }

    [Fact]
    public void The_promote_token_section_names_the_two_permissions_one_repo_expiry_and_renewal()
    {
        var section = Section(File.ReadAllText(RepoFile("docs", "releasing.md")), "promote-token");

        section.ShouldContain("PROMOTE_TOKEN");
        section.ShouldContain("Only select repositories");
        section.ShouldContain("expir");
        section.ShouldContain("renew");
        var permissions = Regex.Matches(section, @"([A-Z][a-z]+): Read and write").Select(m => m.Groups[1].Value).Distinct().Order().ToArray();
        permissions.ShouldBe(["Contents", "Workflows"]);
        section.ShouldNotContain("Read-only");
    }

    [Theory]
    [InlineData("-Source:--upload-pack=x")]
    [InlineData("-Target:--delete")]
    [InlineData("-Since:--all")]
    public void A_parameter_value_starting_with_a_dash_is_refused(string arg)
    {
        var baseSha = MakeRepo(out var repo);
        Commit(repo, "fix.txt", "1", "fix: one");
        var before = Rev(repo, "public-release");

        var result = arg.StartsWith("-Since") ? Sync(repo, arg) : Sync(repo, "-Since", baseSha, arg);

        result.Exit.ShouldNotBe(0);
        (result.Out + result.Err).ShouldContain("must not start with '-'");
        Rev(repo, "public-release").ShouldBe(before);
    }
}
