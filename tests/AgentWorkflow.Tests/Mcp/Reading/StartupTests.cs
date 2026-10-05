using AgentWorkflow.Application;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

public class StartupTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    // TP-88 amendment: role/actor validation is a Session.Start concern now, resolved per call (RequestContext),
    // not at startup — an unknown, missing, or malformed role/actor no longer prevents the host from serving.
    [Theory]
    [InlineData(new object[] { new[] { "--actor", "dev-1" } })]
    [InlineData(new object[] { new[] { "--role", "nobody", "--actor", "dev-1" } })]
    [InlineData(new object[] { new[] { "--role", "system", "--actor", "dev-1" } })]
    [InlineData(new object[] { new[] { "--role", "dev" } })]
    [InlineData(new object[] { new[] { "--role", "dev", "--actor", "dev 1" } })]
    public async Task Missing_or_malformed_session_args_no_longer_fail_startup(string[] args)
    {
        using var host = TestServer.Build(args);

        await host.StartAsync(Ct);
        await host.StopAsync(Ct);
    }

    // Workflow definition load moved from eager startup to per call (ScopedWorkflowRuntime): identity, and so
    // the workflow id in play, resolves per call now, so there's no single definition to load at process start.
    // A missing/invalid file for the id in the token instead faults the call, closed, as an internal-error
    // Violation (ToolAccess.Contained catches it; the exception's own text is deliberately not surfaced - ToolResults.Internal).
    [Theory]
    [InlineData(null)]
    [InlineData("id: broken\n")]
    public async Task Missing_or_invalid_definition_fails_the_call_not_startup(string? yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.yaml");
        if (yaml is not null)
        {
            await File.WriteAllTextAsync(path, yaml, Ct);
        }

        var config = TestServer.Config();
        config["Workflows:default:Path"] = path;

        try
        {
            await using var server = await TestServer.StartAsync("dev", config: config);

            var result = await server.CallAsync(ToolNames.GetWorkItem, new() { ["item"] = "AW-US-1" });

            result.IsError.ShouldBe(true);
            var violation = TestServer.Json(result).GetProperty("violations")[0];
            violation.GetProperty("code").GetString().ShouldBe("internal-error");
            violation.GetProperty("message").GetString().ShouldStartWith("Unexpected failure: ");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("Obsidian:BaseAddress", "ftp://vault/")]
    [InlineData("Obsidian:CertificateThumbprint", "not-hex")]
    [InlineData("Hierarchy:MaxDepth", "0")]
    [InlineData("LegacyReading:TaskType", " ")]
    public async Task Invalid_options_fail_startup(string key, string value)
    {
        var config = TestServer.Config();
        config[key] = value;

        await Should.ThrowAsync<OptionsValidationException>(() => Start(["--role", "dev", "--actor", "dev-1"], config));
    }

    // The registry itself (not a per-id path) is still validated eagerly: an empty/blank Workflows: section is a
    // startup-shape error, not a per-call one.
    [Theory]
    [InlineData("Workflows:default:Path", "")]
    public async Task Invalid_registry_entries_fail_startup(string key, string value)
    {
        var config = TestServer.Config();
        config[key] = value;

        await Should.ThrowAsync<OptionsValidationException>(() => Start(["--role", "dev", "--actor", "dev-1"], config));
    }

    // TP-89 amendment: MaxDepth bound from config, default 8.
    [Theory]
    [InlineData(null, 8)]
    [InlineData("3", 3)]
    public async Task Max_depth_is_bound_from_config(string? configured, int expected)
    {
        var config = TestServer.Config();
        if (configured is not null)
        {
            config["Hierarchy:MaxDepth"] = configured;
        }

        await using var server = await TestServer.StartAsync("dev", config: config);

        server.Services.GetRequiredService<HierarchyOptions>().MaxDepth.ShouldBe(expected);
    }

    // Role/actor now travel in the per-call token (RequestContext is DI-scoped to the call), not the root container.
    [Fact]
    public async Task Session_actor_comes_from_the_per_call_token()
    {
        var vault = new FakeVault()
            .Add("AW-US-2", Notes.Typed("story", "in-progress"))
            .Add("AW-US-2-T1", Notes.Typed("task", "backlog", "parent: \"[[AW-US-2]]\""));
        await using var server = await TestServer.StartAsync("dev", "reviewer-7", replace: s => s.AddSingleton(new HttpClient(vault.Handler)));

        var result = await server.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" });

        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        var stored = (await vault.Reader().GetAsync(new("AW-US-2-T1"), Ct))!.Value;
        stored.Lease!.Owner.Value.ShouldBe("reviewer-7");
    }

    // RelationKinds no longer auto-derives from the (single, startup-loaded) workflow definition: identity, and
    // so the workflow id in play, is per-call now, and the reader is process-wide - there's no one definition to
    // derive kinds from at startup. Operators declare them directly (see ServerComposition.AddObsidianReader).
    [Fact]
    public async Task Relation_kinds_come_from_explicit_config_not_the_definition()
    {
        await using var server = await TestServer.StartAsync("dev");

        server.Services.GetRequiredService<IOptionsMonitor<ObsidianReadingOptions>>().CurrentValue.RelationKinds
            .ShouldBeEmpty();
    }

    [Fact]
    public async Task Configured_relation_kinds_are_bound_as_declared()
    {
        var config = TestServer.Config();
        config["ObsidianReading:RelationKinds:0"] = "depends-on";
        config["ObsidianReading:RelationKinds:1"] = "blocks";

        await using var server = await TestServer.StartAsync("dev", config: config);

        server.Services.GetRequiredService<IOptionsMonitor<ObsidianReadingOptions>>().CurrentValue.RelationKinds
            .ShouldBe(["depends-on", "blocks"], ignoreOrder: true);
    }

    // F-26: the client enforces ObsidianOptions.Timeout itself.
    [Fact]
    public async Task Store_http_client_leaves_timeouts_to_the_client()
    {
        using var host = TestServer.Build(["--role", "dev", "--actor", "dev-1"]);

        host.Services.GetRequiredService<HttpClient>().Timeout.ShouldBe(Timeout.InfiniteTimeSpan);
    }

    // Session and definition fail while composing, store options when the host starts: either way nothing is served.
    private static async Task Start(string[] args, IDictionary<string, string?>? config = null)
    {
        using var host = TestServer.Build(args, config);
        await host.StartAsync(Ct);
        await host.StopAsync(Ct);
    }
}
