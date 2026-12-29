using System.Collections.Concurrent;
using System.Diagnostics;

using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Tests;

// The sample command catalog (samples/commands.yaml) bound to a throwaway git repository, so a test that fires a sample claim, merge or branch
// command changes a temp repo and never the checkout the suite runs from. Every side-effecting command is guarded: aimed at one of the suite's own
// checkouts it throws before its process starts.
internal static class SampleRepo
{
    private static readonly ConcurrentBag<string> Roots = [];
    private static int _exitHooked;

    // The catalog bound to a fresh throwaway repo under the temp folder. The repo is created on the first command run; load-only tests create nothing.
    public static IExpandsPlaceholders Catalog(Func<string, string>? edit = null) => Catalog(edit, Path.GetTempPath(), AppContext.BaseDirectory);

    // Seam overload: the folder the throwaway root goes under and the base directory the protected checkouts are derived from.
    internal static IExpandsPlaceholders Catalog(Func<string, string>? edit, string tempParent, string baseDirectory)
    {
        var root = Path.Combine(tempParent, "aw-sample-repo-" + Guid.NewGuid().ToString("N"));
        var host = new HostLayout(root);
        return new GuardedCatalog(Parse(edit, host), host, baseDirectory, throwaway: true);
    }

    // The catalog bound to a repo the caller owns; guard only, nothing is created.
    public static IExpandsPlaceholders Catalog(HostLayout host, Func<string, string>? edit = null) =>
        new GuardedCatalog(Parse(edit, host), host, AppContext.BaseDirectory, throwaway: false);

    // The catalog text with `lint`, `build` and `run-tests` replaced by a git no-op that prints a test total and exits 0, for tests that submit a task
    // to see the scope or branch rules and not to run dotnet over a throwaway repo that holds no project.
    internal static string PassingChecks(string catalog)
    {
        var text = catalog.ReplaceLineEndings("\n");
        const string Pass = "      name: git\n      args: [-C, \"{worktree}\", -c, 'alias.stub=!echo \"total: 1\"', stub]";
        foreach (var real in new[]
        {
            "      name: dotnet\n      args: [format, --verify-no-changes]",
            "      name: dotnet\n      args: [build, --nologo, -warnaserror]",
            "      name: dotnet\n      args:\n        - test\n        - {if: filter, args: [--filter, \"{filter}\", \"-p:VSTestCLIRunSettings=xUnit.DiagnosticMessages=true\", \"-p:VSTestLogger=console%3Bverbosity=normal\"]}\n"
                + "        - {unless: filter, args: [\"-p:VSTestCLIRunSettings=RunConfiguration.TreatNoTestsAsError=true\"]}",
        })
        {
            if (!text.Contains(real, StringComparison.Ordinal)) throw new InvalidOperationException("The sample catalog no longer holds the command PassingChecks replaces.");
            text = text.Replace(real, Pass, StringComparison.Ordinal);
        }

        return text;
    }

    // The workflow text with the finding `fixed` checks removed, for tests that settle findings to drive a review's flow and hold no worktree for them.
    internal static string WithoutFindingFixGate(string workflow)
    {
        const string Header = "          fixed:\n            roles: dev\n            to: fixed\n            before:\n";
        var text = workflow.ReplaceLineEndings("\n");
        var at = text.IndexOf(Header, StringComparison.Ordinal);
        if (at < 0) throw new InvalidOperationException("The sample workflow no longer holds the finding fixed gate WithoutFindingFixGate removes.");
        var end = text.IndexOf("          # A fix whose every changed file", at, StringComparison.Ordinal);
        if (end < 0) throw new InvalidOperationException("The sample workflow no longer holds the finding fixed-light exit.");
        return text[..at] + "          fixed: {roles: dev, to: fixed}\n" + text[end..];
    }

    // Wraps any catalog with the guard (a hand-written catalog in a test, for instance).
    public static IExpandsPlaceholders Guard(IExpandsPlaceholders inner, HostLayout host) =>
        new GuardedCatalog(inner, host, AppContext.BaseDirectory, throwaway: false);

    // The repo root the catalog's {repo} placeholder resolves to.
    internal static HostLayout HostOf(IExpandsPlaceholders catalog) => ((GuardedCatalog)catalog).Host;

    // The checkout holding repoRoot when it is one of the suite's own (a worktree checkout the tests run from, or the repo that owns it); else null.
    // A nested repo with its own .git, such as a throwaway under bin, is its own first match and so not protected.
    public static string? ProtectedCheckout(string repoRoot) => ProtectedCheckout(repoRoot, AppContext.BaseDirectory);

    internal static string? ProtectedCheckout(string repoRoot, string baseDirectory)
    {
        if (!Path.IsPathRooted(repoRoot)) return null;
        var owner = FirstRepoUp(Path.GetFullPath(repoRoot));
        if (owner is null) return null;
        var protectedRoots = Ancestors(Path.GetFullPath(baseDirectory)).Where(HasGit).ToList();
        var result = protectedRoots.FirstOrDefault(p => string.Equals(p, owner, PathComparison));
        return result;
    }

    // Best-effort delete of a throwaway root; a file git left read-only does not stop it, a locked file leaves the root behind without throwing.
    internal static void DeleteRoot(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var attributes = File.GetAttributes(file);
                if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
            Directory.Delete(root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool HasGit(string dir) => Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git"));

    private static IEnumerable<string> Ancestors(string path)
    {
        for (var dir = new DirectoryInfo(Path.TrimEndingDirectorySeparator(path)); dir is not null; dir = dir.Parent) yield return dir.FullName;
    }

    private static string? FirstRepoUp(string path) => Ancestors(path).FirstOrDefault(HasGit);

    private static CatalogCommandSource Parse(Func<string, string>? edit, HostLayout host)
    {
        var yaml = WithSourceScripts(File.ReadAllText(SamplesCatalogPath()));
        var parsed = CatalogCommandSource.Parse(edit is null ? yaml : edit(yaml), host);
        return parsed.IsOk ? parsed.Value! : throw new InvalidOperationException($"The sample catalog does not load: {parsed.Violation!.Code}: {parsed.Violation.Message}");
    }

    // The sample commands run `{repo}/scripts/*.ps1`; a throwaway repo holds no copy, so the catalog points at the scripts of the checkout the suite runs from.
    // The temp repo holds no copy the task under test could edit, as in production where the scripts live in the main checkout.
    // The two commands that run a suite on a merge get a stand-in for dotnet that only prints a passing total; a test swaps in its own by replacing PassingSuite.
    internal static string WithSourceScripts(string catalog)
    {
        var result = catalog;
        foreach (var (name, runsSuite) in new[]
        {
            ("task-changed-files.ps1", false), ("merge-task.ps1", true), ("merge-refusal.ps1", false), ("prepare-task-worktree.ps1", true),
        })
        {
            var placeholder = $"\"{{repo}}/scripts/{name}\"";
            var relative = Path.Combine("scripts", name);
            var script = Ancestors(AppContext.BaseDirectory).Select(d => Path.Combine(d, relative)).FirstOrDefault(File.Exists)
                ?? throw new FileNotFoundException(relative);
            if (!result.Contains(placeholder, StringComparison.Ordinal)) throw new InvalidOperationException($"The sample catalog no longer runs the {name} script from {{repo}}.");
            var source = $"\"{script.Replace('\\', '/')}\"";
            result = result.Replace(placeholder, runsSuite ? $"{source}, -SuiteCommand, '{PassingSuite}'" : source, StringComparison.Ordinal);
        }

        return result;
    }

    private static readonly Lazy<string> Suite = new(() =>
    {
        var folder = Path.Combine(Path.GetTempPath(), "aw-sample-suite-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, OperatingSystem.IsWindows() ? "suite.cmd" : "suite");
        File.WriteAllText(path, OperatingSystem.IsWindows() ? "@echo total: 1\r\n" : "#!/bin/sh\necho total: 1\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteRoot(folder);
        return path;
    });

    internal static string PassingSuite => Suite.Value;

    private static string SamplesCatalogPath()
    {
        var relative = Path.Combine("samples", "commands.yaml");
        var found = Ancestors(AppContext.BaseDirectory).Select(d => Path.Combine(d, relative)).FirstOrDefault(File.Exists);
        return found ?? throw new FileNotFoundException(relative);
    }

    private static void InitRepo(string root)
    {
        Directory.CreateDirectory(root);
        Git(root, "init", "-q", "-b", "main");
        Git(root, "-c", "user.name=aw-test", "-c", "user.email=aw-test@example.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "init");
        Roots.Add(root);
        if (Interlocked.Exchange(ref _exitHooked, 1) == 0)
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { foreach (var r in Roots) DeleteRoot(r); };
    }

    private static void Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi)!;
        var error = process.StandardError.ReadToEndAsync();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed in '{dir}': {error.Result}");
    }

    private sealed class GuardedCatalog(IExpandsPlaceholders inner, HostLayout host, string baseDirectory, bool throwaway) : IExpandsPlaceholders
    {
        private readonly Lazy<bool> _repo = new(() =>
        {
            if (throwaway) InitRepo(host.RepoRoot);
            return true;
        }, LazyThreadSafetyMode.ExecutionAndPublication);

        private readonly SemaphoreSlim _gate = new(1, 1);

        public HostLayout Host => host;

        public bool Expands(string command) => inner.Expands(command);

        public IEnumerable<CommandSpec> Specs() => inner.Specs().Select(spec => spec with { Run = (context, ct) => RunGuarded(spec, context, ct) });

        // The repo is created before the guard looks: until it has its own .git the walk up from the throwaway root would reach an outer checkout.
        private Task<Outcome<CommandResult>> RunGuarded(CommandSpec spec, CommandContext context, CancellationToken ct)
        {
            _ = _repo.Value;
            if (spec.SideEffects && ProtectedCheckout(host.RepoRoot, baseDirectory) is { } repo)
                throw new InvalidOperationException($"Test tried to run '{spec.Name}' against the suite's own checkout '{repo}'. Use SampleRepo.Catalog() for a throwaway repository.");
            return spec.SideEffects ? RunSerialised(spec, context, ct) : spec.Run(context, ct);
        }

        // git's own worktree bookkeeping is not safe against two `worktree add` at once in one repo (it fails reading a half-written entry), so side effects run one at a time.
        private async Task<Outcome<CommandResult>> RunSerialised(CommandSpec spec, CommandContext context, CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try { return await spec.Run(context, ct); }
            finally { _gate.Release(); }
        }
    }
}
