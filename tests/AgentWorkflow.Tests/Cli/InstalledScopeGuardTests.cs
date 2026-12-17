using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Cli;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

// `aw setup` in a fresh project, then the hook command it wrote run by the hook shell against the built `aw`.
public sealed class InstalledScopeGuardTests : IDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly TempRepo _repo = new();

    // A project path that needs quoting in the installed command.
    private readonly string _project;
    private readonly string _keys;
    private readonly string _bin;

    public InstalledScopeGuardTests()
    {
        _project = Directory.CreateDirectory(Path.Combine(_repo.Base, "my user's project")).FullName;
        Directory.CreateDirectory(Path.Combine(_project, ".git"));
        _keys = Path.Combine(_repo.Base, "keys");
        _bin = Directory.CreateDirectory(Path.Combine(_repo.Base, "bin")).FullName;
        var aw = Path.Combine(_bin, SetupCommand.CliCommand);
        var dll = Path.Combine(AppContext.BaseDirectory, "AgentWorkflow.Cli.dll").Replace('\\', '/');
        File.WriteAllText(aw, $"#!/bin/sh\nexec dotnet \"{dll}\" \"$@\"\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(aw, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        else
        {
            // Setup's PATH check on Windows looks for an extension; the hook shell takes the script above first.
            File.WriteAllText(aw + ".cmd", "@exit /b 1\r\n");
        }
    }

    public void Dispose() => _repo.Dispose();

    [Theory]
    [InlineData("Write", "file_path", "docs/out.md", false)]
    [InlineData("Write", "file_path", "src/A/in.cs", true)]
    [InlineData("NotebookEdit", "notebook_path", "docs/n.ipynb", false)]
    [InlineData("NotebookEdit", "notebook_path", "src/A/n.ipynb", true)]
    public async Task The_installed_hook_allows_only_edits_inside_the_claimed_scope(string tool, string key, string path, bool allowed)
    {
        var (command, matcher) = await SetUpAndClaim();
        Regex.IsMatch(tool, $"^(?:{matcher})$").ShouldBeTrue();

        var (exit, error) = await RunHook(command, tool, key, path, "dev", "dev-1");

        if (allowed)
        {
            exit.ShouldBe(0, error);
        }
        else
        {
            exit.ShouldBe(2, error);
            error.ShouldContain("out-of-scope");
        }
    }

    [Theory]
    [InlineData(null, "dev-1", "no role given", "AGENT_ROLE")]
    [InlineData("dev", null, "no actor given", "AGENT_ACTOR")]
    public async Task The_installed_hook_blocks_an_agent_with_no_identity(string? role, string? actor, string missing, string variable)
    {
        var (command, _) = await SetUpAndClaim();

        var (exit, error) = await RunHook(command, "Write", "file_path", "src/A/in.cs", role, actor);

        exit.ShouldBe(2, error);
        error.ShouldContain(missing);
        error.ShouldContain(variable);
    }

    private async Task<(string Command, string Matcher)> SetUpAndClaim()
    {
        var stderr = new StringWriter();
        var workflow = Path.Combine(TestFixtures.Dir, "server-engine.yaml");
        var exit = SetupCommand.Run(["--client", "claude", "--dir", _project, "--keys-dir", _keys, "--workflow", workflow], new EmbeddedSetupAssets(), ClientProfile.Embedded(), new StringWriter(), stderr, null, _bin, passphrase: new FixedPassphrase());
        exit.ShouldBe(0, stderr.ToString());

        var fields = new Dictionary<string, object?>
        {
            [HierarchyFields.Type] = "story",
            [LeaseFields.ClaimedBy] = "dev-1",
            [LeaseFields.Expires] = "2099-01-01T00:00:00Z",
            [FileScope.Key] = new List<object?> { "src/A/**" },
        };
        var store = new FileStateStore(Path.Combine(_project, ".agentworkflow", "items"));
        (await store.Seed(new ItemSnapshot("STORY-001", "working", fields, 0), Ct)).IsOk.ShouldBeTrue();

        var group = JsonNode.Parse(File.ReadAllText(Path.Combine(_project, ".claude", "settings.json")))!["hooks"]!["PreToolUse"]!.AsArray().ShouldHaveSingleItem()!;
        var command = group["hooks"]!.AsArray().ShouldHaveSingleItem()!["command"]!.GetValue<string>();
        return (command, group["matcher"]!.GetValue<string>());
    }

    private async Task<(int Exit, string Error)> RunHook(string command, string tool, string key, string path, string? role, string? actor)
    {
        var info = new ProcessStartInfo(ScopeHookTests.Shell())
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _project,
        };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(command);
        info.Environment["PATH"] = _bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");

        // Only the env file setup wrote may configure the check.
        foreach (var name in info.Environment.Keys.Where(k => k.Contains("__", StringComparison.Ordinal)).ToList())
        {
            info.Environment.Remove(name);
        }

        info.Environment.Remove(ScopeHook.RoleVariable);
        info.Environment.Remove(ScopeHook.ActorVariable);
        if (role is not null)
        {
            info.Environment[ScopeHook.RoleVariable] = role;
        }

        if (actor is not null)
        {
            info.Environment[ScopeHook.ActorVariable] = actor;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        using var process = Process.Start(info)!;
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
            var edit = new Dictionary<string, object?>
            {
                ["cwd"] = _project,
                ["hook_event_name"] = "PreToolUse",
                ["tool_name"] = tool,
                ["tool_input"] = new Dictionary<string, string> { [key] = path },
            };
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(edit));
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);
            await stdout;

            return (process.ExitCode, await stderr);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    private sealed class FixedPassphrase : IPassphraseSource
    {
        public Outcome<char[]> Read(string prompt) => Outcome.Ok("guard passphrase".ToCharArray());
    }
}
