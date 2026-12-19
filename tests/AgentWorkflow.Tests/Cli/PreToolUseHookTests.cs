using System.Diagnostics;
using System.Text.Json;
using AgentWorkflow.Cli;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Composition;
using AgentWorkflow.Mcp;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

// The verb end to end: stdin JSON → realpath → claimed item from the file store → exit code + stderr.
public sealed class PreToolUseHookTests : IDisposable
{
    private const string Live = "2099-01-01T00:00:00Z";
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly TempRepo _repo = new();
    private readonly Dictionary<string, string?> _config = TestServer.Config();

    public void Dispose() => _repo.Dispose();

    private string Root => _config["Store:File:Root"]!;

    private async Task Seed(string id, string type = "story", string owner = "dev-1", string expires = Live, string[]? scope = null)
    {
        var fields = new Dictionary<string, object?>
        {
            [HierarchyFields.Type] = type,
            [LeaseFields.ClaimedBy] = owner,
            [LeaseFields.Expires] = expires,
            [FileScope.Key] = (scope ?? ["src/A/**"]).Cast<object?>().ToList(),
        };
        (await new FileStateStore(Root).Seed(new ItemSnapshot(id, "working", fields, 0), Ct)).IsOk.ShouldBeTrue();
    }

    private string Input(string filePath, string? cwd = null) =>
        JsonSerializer.Serialize(new { session_id = "s", cwd = cwd ?? _repo.Root, hook_event_name = "PreToolUse", tool_name = "Edit", tool_input = new { file_path = filePath } });

    private string NotebookInput(params (string Key, object? Value)[] paths)
    {
        var tool = paths.ToDictionary(p => p.Key, p => p.Value);
        return JsonSerializer.Serialize(new { session_id = "s", cwd = _repo.Root, hook_event_name = "PreToolUse", tool_name = "NotebookEdit", tool_input = tool });
    }

    private IHost Host(Action<IServiceCollection>? replace = null, string actor = "dev-1", Dictionary<string, string?>? extra = null, params string[] hookArgs)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        var config = new Dictionary<string, string?>(_config);
        foreach (var (k, v) in extra ?? [])
        {
            config[k] = v;
        }

        builder.Configuration.AddInMemoryCollection(config).AddCommandLine(HookCommand.Options(["hook", "pre-tool-use", "--role", "dev", "--actor", actor, .. hookArgs]));
        builder.AddAgentWorkflowServices(AgentWorkflow.Application.Telemetry.TelemetryNames.Hosts.Cli);
        replace?.Invoke(builder.Services);
        return builder.Build();
    }

    private async Task<(int Code, string Stderr)> Run(string stdin, Func<IHost>? host = null)
    {
        using var err = new StringWriter();
        var code = await HookCommand.RunAsync(host ?? (() => Host()), new StringReader(stdin), err, Ct);
        return (code, err.ToString());
    }

    private string BrokenWorkflow()
    {
        var path = Path.Combine(_repo.Root, "broken.workflow.yaml");
        File.WriteAllText(path, "id: broken\n");
        return path;
    }

    [Fact]
    public async Task Workflow_id_must_name_the_served_workflow_and_a_broken_definition_exits_2()
    {
        await Seed("STORY-001");
        var broken = new Dictionary<string, string?> { ["Workflows:default:Path"] = BrokenWorkflow() };

        var (named, namedErr) = await Run(Input("src/A/x.cs"), () => Host(hookArgs: ["--workflow-id", "default"]));
        var (code, _) = await Run(Input("src/A/x.cs"), () => Host(extra: broken));

        named.ShouldBe(0, namedErr);
        code.ShouldBe(2);
    }

    [Fact]
    public async Task Unknown_workflow_id_exits_2()
    {
        await Seed("STORY-001");

        var (code, _) = await Run(Input("src/A/x.cs"), () => Host(hookArgs: ["--workflow-id", "nope"]));

        code.ShouldBe(2);
    }

    [Fact]
    public async Task In_scope_edit_exits_0()
    {
        await Seed("STORY-001");

        var (code, stderr) = await Run(Input("src/A/x.cs"));

        code.ShouldBe(0, stderr);
    }

    [Fact]
    public async Task Out_of_scope_exits_2_naming_path_and_scope()
    {
        await Seed("STORY-001");

        var (code, stderr) = await Run(Input("docs/x.md"));

        code.ShouldBe(2);
        stderr.ShouldContain("out-of-scope");
        stderr.ShouldContain("docs/x.md");
        stderr.ShouldContain("src/A/**");
    }

    [Fact]
    public async Task No_claim_exits_2_no_file_scope()
    {
        var (code, stderr) = await Run(Input("src/A/x.cs"));

        code.ShouldBe(2);
        stderr.ShouldContain("no-file-scope");
    }

    [Fact]
    public async Task Store_fault_exits_2()
    {
        await File.WriteAllTextAsync(Path.Combine(Root, "STORY-001.md"), "---\n: : not yaml [\n", Ct);

        var (code, stderr) = await Run(Input("src/A/x.cs"));

        code.ShouldBe(2);
        stderr.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task Startup_failure_or_any_exception_exits_2()
    {
        (await Run(Input("src/A/x.cs"), () => Host(actor: ""))).Code.ShouldBe(2);
        (await Run(Input("src/A/x.cs"), () => throw new InvalidOperationException("boom"))).Code.ShouldBe(2);
    }

    [Fact]
    public async Task Leases_on_unscoped_types_are_ignored()
    {
        await Seed("DEC-001", type: "decision", scope: ["src/**"]);

        (await Run(Input("src/A/x.cs"))).Code.ShouldBe(2);
    }

    [Fact]
    public async Task Other_holders_and_expired_leases_are_not_the_claim()
    {
        await Seed("STORY-001", owner: "dev-2");
        await Seed("STORY-002", expires: "2020-01-01T00:00:00Z");

        (await Run(Input("src/A/x.cs"))).Code.ShouldBe(2);
    }

    [Fact]
    public async Task Several_claims_exit_2_not_first_match()
    {
        await Seed("STORY-001");
        await Seed("STORY-002", scope: ["docs/**"]);

        var (code, stderr) = await Run(Input("src/A/x.cs"));

        code.ShouldBe(2);
        stderr.ShouldContain("STORY-001");
        stderr.ShouldContain("STORY-002");
    }

    [Theory]
    [InlineData("")]
    [InlineData("{not json")]
    [InlineData("[]")]
    [InlineData("{\"cwd\":\"/tmp\"}")]
    [InlineData("{\"cwd\":\"/tmp\",\"tool_input\":{}}")]
    [InlineData("{\"tool_input\":{\"file_path\":\"src/A/x.cs\"}}")]
    public async Task Bad_stdin_exits_2(string stdin)
    {
        await Seed("STORY-001");

        (await Run(stdin)).Code.ShouldBe(2);
    }

    [Fact]
    public async Task Notebook_path_in_scope_exits_0()
    {
        await Seed("STORY-001");

        (await Run(NotebookInput(("notebook_path", "src/A/n.ipynb")))).Code.ShouldBe(0);
    }

    [Fact]
    public async Task Notebook_path_out_of_scope_exits_2()
    {
        await Seed("STORY-001");

        var (code, stderr) = await Run(NotebookInput(("notebook_path", "docs/n.ipynb")));

        code.ShouldBe(2);
        stderr.ShouldContain("out-of-scope");
    }

    // A second key must not carry the edit past the check, in either order.
    [Theory]
    [InlineData("src/A/x.cs", "docs/n.ipynb")]
    [InlineData("docs/x.cs", "src/A/n.ipynb")]
    public async Task Both_paths_are_checked_and_one_out_of_scope_exits_2(string filePath, string notebookPath)
    {
        await Seed("STORY-001");

        var (code, _) = await Run(NotebookInput(("file_path", filePath), ("notebook_path", notebookPath)));

        code.ShouldBe(2);
    }

    [Fact]
    public async Task Both_paths_in_scope_exit_0()
    {
        await Seed("STORY-001");

        (await Run(NotebookInput(("file_path", "src/A/x.cs"), ("notebook_path", "src/A/n.ipynb")))).Code.ShouldBe(0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData(42)]
    public async Task Blank_or_wrong_type_notebook_path_exits_2(object? value)
    {
        await Seed("STORY-001");

        var (code, stderr) = await Run(NotebookInput(("notebook_path", value)));

        code.ShouldBe(2);
        stderr.ShouldContain("tool_input.notebook_path");
    }

    [Fact]
    public async Task Neither_path_names_both_keys()
    {
        await Seed("STORY-001");

        var (code, stderr) = await Run(NotebookInput());

        code.ShouldBe(2);
        stderr.ShouldContain("tool_input.file_path");
        stderr.ShouldContain("tool_input.notebook_path");
    }

    [Fact(Timeout = 120_000)]
    public async Task Slow_store_exits_2_within_timeout()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var timeout = TimeSpan.FromMilliseconds(300);
        var watch = Stopwatch.StartNew();

        var (code, stderr) = await Run(Input("src/A/x.cs"), () => Host(HangingStore, extra: new() { ["Hook:Timeout"] = timeout.ToString() }));

        code.ShouldBe(2);
        stderr.ShouldContain("no answer within");
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20));
    }

    // Through the verb: escapes block before the store is asked.
    [Fact]
    public async Task Symlink_escape_exits_2()
    {
        await Seed("STORY-001", scope: ["**"]);
        _repo.Link(_repo.In("src", "A", "leak.cs"), Path.Combine(_repo.Outside, "secret.cs"), directory: false);

        var (code, stderr) = await Run(Input("src/A/leak.cs"));

        code.ShouldBe(2);
        stderr.ShouldContain("path-outside-root");
    }

    [Fact]
    public async Task No_git_ancestor_exits_2()
    {
        await Seed("STORY-001", scope: ["**"]);

        (await Run(Input("secret.cs", cwd: _repo.Outside))).Code.ShouldBe(2);
    }

    // The real store until the host has started, then a store that ignores cancellation, as a wedged transport might.
    private void HangingStore(IServiceCollection services)
    {
        var store = new Hang(new FileStateStore(Root));
        var built = EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(Root, "plans")), Path.Combine(TestFixtures.Dir, "server-engine.yaml"), workflowId: "default");
        built.Value!.UseFor(services);
        services.AddSingleton<IHostedService>(new Arm(store));
    }

    private sealed class Arm(Hang store) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            store.Armed = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Hang(FileStateStore inner) : IStateStore, IItemIndex
    {
        public bool Armed { get; set; }

        public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) => Armed ? Wedge<ItemSnapshot?>() : inner.Get(itemId, ct);

        public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
            Armed ? Wedge<Outcome<ItemSnapshot>>() : inner.Apply(itemId, expectedToken, ops, ct);

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) =>
            Armed ? Wedge<IReadOnlyList<ItemSnapshot>>() : inner.Find(filter, ct);

        private static async Task<T> Wedge<T>()
        {
            await Task.Delay(TimeSpan.FromSeconds(30), CancellationToken.None);
            return default!;
        }
    }
}
