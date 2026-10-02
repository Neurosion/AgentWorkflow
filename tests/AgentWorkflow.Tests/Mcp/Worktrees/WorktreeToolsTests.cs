using System.Diagnostics;
using AgentWorkflow.Application;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Worktrees;

// Real git in a temp repo: the adapter is the thing under test.
public sealed class WorktreeToolsTests : IDisposable
{
    private const string Item = "AW-US-1-T1";

    private readonly string _repo = Path.Combine(Path.GetTempPath(), $"aw-wt-{Guid.NewGuid():N}");

    private readonly FakeVault _vault = new FakeVault()
        .Add(Item, Notes.Typed("task", "backlog",
            "parent: \"[[AW-US-1]]\"\nlease:\n  owner: dev-1\n  expires: 2099-01-01T00:00:00Z\nscope:\n  - src/A/**"))
        .Add("AW-US-1-T2", Notes.Typed("task", "backlog", "parent: \"[[AW-US-1]]\""));

    public WorktreeToolsTests()
    {
        Directory.CreateDirectory(_repo);
        Git("init", "-q");
        Git("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "--allow-empty", "-m", "init");
    }

    private Task<TestServer> Start(string actor = "dev-1", string role = "dev") =>
        TestServer.StartAsync(role, actor, replace: s => s.AddSingleton(new HttpClient(_vault.Handler)),
            config: new Dictionary<string, string?>(TestServer.Config()) { ["Worktree:RepoRoot"] = _repo });

    [Fact]
    public async Task Holder_gets_a_branch_and_worktree_and_a_second_call_returns_the_same()
    {
        await using var server = await Start();

        var first = TestServer.Json(await server.CallAsync(ToolNames.OpenWorktree, new() { ["item"] = Item }));
        var again = TestServer.Json(await server.CallAsync(ToolNames.OpenWorktree, new() { ["item"] = Item }));

        first.GetProperty("branch").GetString().ShouldBe($"task/{Item}");
        first.GetProperty("created").GetBoolean().ShouldBeTrue();
        Directory.Exists(first.GetProperty("path").GetString()).ShouldBeTrue();
        Git("branch", "--list", $"task/{Item}").ShouldContain($"task/{Item}");
        again.GetProperty("created").GetBoolean().ShouldBeFalse();
        again.GetProperty("path").GetString().ShouldBe(first.GetProperty("path").GetString());
    }

    [Fact]
    public async Task Existing_branch_is_reused_when_the_worktree_is_gone()
    {
        Git("branch", $"task/{Item}");
        await using var server = await Start();

        var result = TestServer.Json(await server.CallAsync(ToolNames.OpenWorktree, new() { ["item"] = Item }));

        result.GetProperty("created").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Non_holder_and_unleased_items_are_refused()
    {
        await using var other = await Start("dev-2");
        var notHolder = await other.CallAsync(ToolNames.OpenWorktree, new() { ["item"] = Item });
        await using var holder = await Start();
        var unleased = await holder.CallAsync(ToolNames.OpenWorktree, new() { ["item"] = "AW-US-1-T2" });

        foreach (var result in new[] { notHolder, unleased })
        {
            result.IsError.ShouldBe(true);
            TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("no-file-scope");
        }

        Directory.Exists(Path.Combine(_repo, "agents")).ShouldBeFalse();
    }

    [Fact]
    public async Task Role_without_a_file_scoped_stage_is_denied()
    {
        await using var ba = await Start("ba-1", "business-analyst");

        var result = await ba.CallAsync(ToolNames.OpenWorktree, new() { ["item"] = Item });

        TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("role-denied");
    }

    public void Dispose()
    {
        // Git marks objects read-only on Windows.
        foreach (var file in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_repo, recursive: true);
    }

    private string Git(params string[] args)
    {
        var info = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-C");
        info.ArgumentList.Add(_repo);
        foreach (var a in args)
        {
            info.ArgumentList.Add(a);
        }

        using var p = Process.Start(info)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.ShouldBe(0, p.StandardError.ReadToEnd());
        return output;
    }
}
