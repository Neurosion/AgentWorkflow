using System.Diagnostics;

using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;

using Shouldly;

namespace AgentWorkflow.Core.Tests;

// SampleRepo binds the sample command catalog to a throwaway repo and refuses side-effecting commands aimed at the suite's own checkout.
public sealed class SampleRepoGuardTests : IDisposable
{
    private const string Env = "[PATH, HOME, USERPROFILE, APPDATA, LOCALAPPDATA, TEMP, TMP, SystemRoot]";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aw-sample-repo-guard-" + Guid.NewGuid().ToString("N"));

    public SampleRepoGuardTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => SampleRepo.DeleteRoot(_dir);

    private sealed class NullBuffer : IWriteBuffer
    {
        public void Add(WriteOp op)
        {
        }
    }

    private static CommandContext Context(string id, IReadOnlyDictionary<string, object?>? inputs = null) =>
        new(new ItemSnapshot(id, "backlog", new Dictionary<string, object?>(), 0), "dev", inputs ?? new Dictionary<string, object?>(), new NullBuffer());

    private static CommandSpec Spec(IExpandsPlaceholders catalog, string name) => catalog.Specs().Single(s => s.Name == name);

    private static Dictionary<string, object?> OnMain() => new() { ["base"] = "main" };

    private static string SuiteCheckout()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, ".git")) || File.Exists(Path.Combine(dir.FullName, ".git"))) return dir.FullName;
        throw new InvalidOperationException("The suite does not run from a git checkout.");
    }

    private static string Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false" }.Concat(args)) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.ShouldBe(0, error.Result);
        return output.Replace("\r", "").Trim();
    }

    private static string CheckoutState(string checkout) =>
        Git(checkout, "for-each-ref", "--format=%(refname) %(objectname)", "refs/heads") + "\n--\n" + Git(checkout, "worktree", "list", "--porcelain");

    private string NewDir(string name)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private string Fixture(string name, bool git)
    {
        var path = NewDir(name);
        if (git) Directory.CreateDirectory(Path.Combine(path, ".git"));
        return path;
    }

    private static IExpandsPlaceholders Hand(string yaml, HostLayout host) => CatalogCommandSource.Parse(yaml, host).Value!;

    [Fact]
    public async Task H1_a_side_effecting_command_aimed_at_the_suite_checkout_is_refused_before_its_process_starts()
    {
        var checkout = SuiteCheckout();
        var sentinel = Path.Combine(NewDir("sentinel"), "touched.txt");
        var host = new HostLayout(checkout);
        var yaml = $"""
            commands:
              touch-sentinel:
                executable:
                  name: pwsh
                  args: [-NoProfile, -NonInteractive, -Command, 'New-Item "{sentinel}"']
                env: {Env}
            """;
        var spec = Spec(SampleRepo.Guard(Hand(yaml, host), host), "touch-sentinel");

        var thrown = await Should.ThrowAsync<InvalidOperationException>(() => spec.Run(Context("H1"), CancellationToken.None));

        thrown.Message.ShouldContain("'touch-sentinel'");
        thrown.Message.ShouldContain(checkout);
        File.Exists(sentinel).ShouldBeFalse();
    }

    [Fact]
    public void H2_a_worktree_checkout_and_the_repo_that_owns_it_are_both_protected()
    {
        var main = Fixture("h2-main", git: true);
        var wt = NewDir(Path.Combine("h2-main", "wt"));
        File.WriteAllText(Path.Combine(wt, ".git"), "gitdir: ../.git/worktrees/wt");
        var bin = NewDir(Path.Combine("h2-main", "wt", "bin", "Debug"));
        Directory.CreateDirectory(Path.Combine(wt, "src"));

        SampleRepo.ProtectedCheckout(wt, bin).ShouldBe(wt);
        SampleRepo.ProtectedCheckout(Path.Combine(wt, "src"), bin).ShouldBe(wt);
        SampleRepo.ProtectedCheckout(main, bin).ShouldBe(main);
    }

    [Fact]
    public async Task H3_a_read_only_command_on_the_suite_checkout_still_runs()
    {
        var checkout = SuiteCheckout();
        var host = new HostLayout(checkout);
        var yaml = $$"""
            commands:
              head:
                read-only: true
                executable:
                  name: git
                  args: [-C, "{repo}", rev-parse, HEAD]
                env: {{Env}}
            """;
        var spec = Spec(SampleRepo.Guard(Hand(yaml, host), host), "head");

        var result = await spec.Run(Context("H3"), CancellationToken.None);

        result.IsOk.ShouldBeTrue();
        var sha = Convert.ToString(result.Value!.Value)!.Trim();
        sha.ShouldBe(Git(checkout, "rev-parse", "HEAD"));
        sha.Length.ShouldBe(40);
    }

    private sealed class FakeCatalog(CommandSpec spec) : IExpandsPlaceholders
    {
        public bool Expands(string command) => command == spec.Name;

        public IEnumerable<CommandSpec> Specs() => [spec];
    }

    [Fact]
    public void H4_the_guard_keeps_every_field_of_the_wrapped_spec()
    {
        var inner = new CommandSpec("probe", Effect.Writes, TimeSpan.FromSeconds(7), (_, _) => Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult("x"))),
            [new FacetRequirement("facet-a")], SideEffects: true);
        var guarded = SampleRepo.Guard(new FakeCatalog(inner), new HostLayout(""));

        var spec = guarded.Specs().Single();

        spec.Name.ShouldBe(inner.Name);
        spec.Effect.ShouldBe(inner.Effect);
        spec.Timeout.ShouldBe(inner.Timeout);
        spec.Requires.ShouldBe(inner.Requires);
        spec.SideEffects.ShouldBe(inner.SideEffects);
        guarded.Expands("probe").ShouldBeTrue();
        guarded.Expands("other").ShouldBeFalse();
    }

    [Fact]
    public void H5_loading_a_throwaway_catalog_creates_nothing()
    {
        var parent = NewDir("h5");

        var catalog = SampleRepo.Catalog(null, parent, AppContext.BaseDirectory);
        _ = catalog.Specs().ToList();
        catalog.Expands("open-worktree").ShouldBeTrue();

        Directory.GetFileSystemEntries(parent).ShouldBeEmpty();
    }

    [Fact]
    public async Task H6_the_first_run_creates_the_throwaway_repo_and_leaves_the_suite_checkout_alone()
    {
        var checkout = SuiteCheckout();
        var before = CheckoutState(checkout);
        var catalog = SampleRepo.Catalog();

        var result = await Spec(catalog, "open-worktree").Run(Context("H6", OnMain()), CancellationToken.None);

        result.IsOk.ShouldBeTrue($"{result.Violation?.Code}: {result.Violation?.Message}");
        var root = SampleRepo.HostOf(catalog).RepoRoot;
        Path.GetDirectoryName(root).ShouldBe(Path.TrimEndingDirectorySeparator(Path.GetTempPath()));
        Path.GetFileName(root).ShouldMatch("^aw-sample-repo-[0-9a-f]{32}$");
        Directory.Exists(Path.Combine(root, ".git")).ShouldBeTrue();
        Git(root, "rev-parse", "--abbrev-ref", "main").ShouldBe("main");
        Git(root, "rev-list", "--count", "main").ShouldBe("1");
        Git(root, "log", "-1", "--format=%s", "main").ShouldBe("init");
        Git(root, "for-each-ref", "--format=%(refname)", "refs/heads").ShouldBe("refs/heads/main\nrefs/heads/task/H6");
        Directory.Exists(SampleRepo.HostOf(catalog).Worktree("H6")).ShouldBeTrue();
        var after = CheckoutState(checkout);
        after.ShouldBe(before);
        after.ShouldNotContain("task/H6");
    }

    [Fact]
    public async Task H7_the_repo_is_created_before_the_guard_walks_up_from_the_throwaway_root()
    {
        var home = Fixture("h7-home", git: true);
        var baseDirectory = NewDir(Path.Combine("h7-home", "checkout", "bin"));
        var parent = NewDir(Path.Combine("h7-home", "tmp"));
        var catalog = SampleRepo.Catalog(null, parent, baseDirectory);
        SampleRepo.ProtectedCheckout(parent, baseDirectory).ShouldBe(home);

        var result = await Spec(catalog, "open-worktree").Run(Context("H7", OnMain()), CancellationToken.None);

        result.IsOk.ShouldBeTrue($"{result.Violation?.Code}: {result.Violation?.Message}");
        Directory.GetDirectories(parent, "aw-sample-repo-*").Length.ShouldBe(1);
    }

    [Fact]
    public async Task H8_eight_parallel_first_runs_initialise_the_repo_once()
    {
        var catalog = SampleRepo.Catalog();
        var spec = Spec(catalog, "open-worktree");

        var results = await Task.WhenAll(Enumerable.Range(1, 8).Select(i => Task.Run(() => spec.Run(Context($"P{i}", OnMain()), CancellationToken.None))));

        results.Select(r => r.IsOk).ShouldAllBe(ok => ok, string.Join("; ", results.Where(r => !r.IsOk).Select(r => r.Violation!.Message)));
        var root = SampleRepo.HostOf(catalog).RepoRoot;
        Git(root, "for-each-ref", "--format=%(refname)", "refs/heads/task").Split('\n').Order().ShouldBe(Enumerable.Range(1, 8).Select(i => $"refs/heads/task/P{i}").Order());
        Git(root, "rev-list", "--count", "main").ShouldBe("1");
        Git(root, "worktree", "list", "--porcelain").Split('\n').Count(l => l.StartsWith("worktree ", StringComparison.Ordinal)).ShouldBe(9);
    }

    [Fact]
    public async Task H9_an_unconfigured_host_is_not_guarded()
    {
        var host = new HostLayout("");
        var yaml = $"""
            commands:
              version:
                executable:
                  name: git
                  args: [--version]
                env: {Env}
            """;
        var inner = Hand(yaml, host);
        SampleRepo.ProtectedCheckout("").ShouldBeNull();

        var guarded = await Spec(SampleRepo.Guard(inner, host), "version").Run(Context("H9"), CancellationToken.None);
        var plain = await Spec(inner, "version").Run(Context("H9"), CancellationToken.None);

        guarded.IsOk.ShouldBeTrue();
        Convert.ToString(guarded.Value!.Value).ShouldBe(Convert.ToString(plain.Value!.Value));
    }

    [Fact]
    public void H10_paths_to_the_same_checkout_are_recognised_and_a_sibling_with_a_shared_prefix_is_not()
    {
        var root = Fixture("h10", git: true);
        var sibling = Fixture("h102", git: true);
        var baseDirectory = NewDir(Path.Combine("h10", "bin"));
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        var sep = Path.DirectorySeparatorChar;

        SampleRepo.ProtectedCheckout(root + sep, baseDirectory).ShouldBe(root);
        SampleRepo.ProtectedCheckout(root.Replace('\\', '/'), baseDirectory).ShouldBe(root);
        SampleRepo.ProtectedCheckout(Path.Combine(root, "sub"), baseDirectory).ShouldBe(root);
        if (OperatingSystem.IsWindows()) SampleRepo.ProtectedCheckout(root.ToUpperInvariant(), baseDirectory).ShouldBe(root);
        SampleRepo.ProtectedCheckout(sibling, baseDirectory).ShouldBeNull();
    }

    [Fact]
    public void H11_a_nested_repo_under_the_base_directory_is_not_protected()
    {
        Fixture("h11", git: true);
        var baseDirectory = NewDir(Path.Combine("h11", "bin"));
        var nested = NewDir(Path.Combine("h11", "bin", "nested"));
        Directory.CreateDirectory(Path.Combine(nested, ".git"));

        SampleRepo.ProtectedCheckout(nested, baseDirectory).ShouldBeNull();
    }

    [Fact]
    public async Task H12_a_caller_owned_repo_is_used_as_is_and_the_suite_checkout_is_still_refused()
    {
        var owned = NewDir("h12-owned");
        Git(owned, "init", "-q", "-b", "main");
        Git(owned, "commit", "-q", "--allow-empty", "-m", "seed");
        var host = new HostLayout(owned);
        var catalog = SampleRepo.Catalog(host);

        var result = await Spec(catalog, "open-worktree").Run(Context("H12", OnMain()), CancellationToken.None);

        result.IsOk.ShouldBeTrue($"{result.Violation?.Code}: {result.Violation?.Message}");
        SampleRepo.HostOf(catalog).RepoRoot.ShouldBe(owned);
        Git(owned, "for-each-ref", "--format=%(refname)", "refs/heads").ShouldBe("refs/heads/main\nrefs/heads/task/H12");
        Directory.Exists(host.Worktree("H12")).ShouldBeTrue();

        var checkout = SuiteCheckout();
        var sentinel = Path.Combine(NewDir("h12-sentinel"), "touched.txt");
        var yaml = $"""
            commands:
              open-worktree:
                executable:
                  name: pwsh
                  args: [-NoProfile, -NonInteractive, -Command, 'New-Item "{sentinel}"']
                env: {Env}
            """;
        var thrown = await Should.ThrowAsync<InvalidOperationException>(() =>
            Spec(SampleRepo.Catalog(new HostLayout(checkout), _ => yaml), "open-worktree").Run(Context("H12b"), CancellationToken.None));
        thrown.Message.ShouldContain("'open-worktree'");
        thrown.Message.ShouldContain(checkout);
        File.Exists(sentinel).ShouldBeFalse();
    }

    [Fact]
    public void H13_the_edit_changes_the_catalog_text()
    {
        var renamed = SampleRepo.Catalog(y => y.Replace("open-worktree:", "open-wt:"));
        var names = renamed.Specs().Select(s => s.Name).ToList();
        names.ShouldContain("open-wt");
        names.ShouldNotContain("open-worktree");

        var written = SampleRepo.Catalog(_ => "commands:\n  only-one:\n    executable: git\n    read-only: true\n");
        written.Specs().Select(s => s.Name).ToList().ShouldBe(["only-one"]);
    }

    [Fact]
    public void H14_cleanup_removes_a_root_with_read_only_files_and_survives_a_locked_one()
    {
        var root = NewDir("h14-ro");
        var file = Path.Combine(root, "sub", "object");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "x");
        File.SetAttributes(file, FileAttributes.ReadOnly);

        SampleRepo.DeleteRoot(root);

        Directory.Exists(root).ShouldBeFalse();

        var locked = NewDir("h14-locked");
        using (new FileStream(Path.Combine(locked, "held"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            Should.NotThrow(() => SampleRepo.DeleteRoot(locked));
            Directory.Exists(locked).ShouldBe(OperatingSystem.IsWindows());
        }
    }
}
