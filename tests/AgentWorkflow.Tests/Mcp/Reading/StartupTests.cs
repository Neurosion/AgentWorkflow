using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Mcp;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Mcp.Composition;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;
using AgentWorkflow.Application;
using AgentWorkflow.Stores.FileSystem;

namespace AgentWorkflow.Tests.Mcp.Reading;

public class StartupTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    // Role/actor validation is a Session.Start concern now, resolved per call (RequestContext),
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

    // An unreachable store (e.g. Obsidian not running) is an outage, not a setup fault: the host starts and the call reports it.
    [Theory]
    [InlineData("store-down")]
    [InlineData("circuit-open")]
    public async Task An_unreachable_store_does_not_fail_startup_and_the_call_reports_it(string code)
    {
        var dir = Directory.CreateTempSubdirectory("aw-down").FullName;
        var thrown = new ItemIndexUnavailableException(new Violation(code, "store unreachable"));
        var store = new ToolResultsTests.FaultyStore(new FileStateStore(dir), thrown) { Armed = true };
        var built = EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(dir, "plans")), Path.Combine(TestFixtures.Dir, "server-engine.yaml"), workflowId: "default");
        await using var server = await TestServer.StartAsync("dev", replace: s => built.Value!.UseFor(s));

        var result = await server.CallAsync(ToolNames.GetItem, new() { ["item"] = "STORY-001" });

        result.IsError.ShouldBe(true);
        TestServer.Json(result).GetProperty("violations").EnumerateArray().Single().GetProperty("message").GetString()!.ShouldContain(code);
    }

    // The definition loads when the host starts: a missing or invalid file stops startup, naming the file.
    [Theory]
    [InlineData(null)]
    [InlineData("id: broken")]
    public async Task Missing_or_invalid_definition_fails_startup(string? yaml)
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
            var failure = await Should.ThrowAsync<OptionsValidationException>(() => Start([], config));

            failure.Failures.ShouldHaveSingleItem().ShouldContain(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("Store:Kind", "bogus")]
    [InlineData("Store:File:Root", "relative/folder")]
    [InlineData("Store:File:Root", "C:/aw-no-such-folder-for-tests")]
    [InlineData("Store:File:NotesFolder", "../outside")]
    [InlineData("Views:MaxPartChars", "0")]
    [InlineData("Views:MaxPartChars", "-1")]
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

    // Role/actor now travel in the per-call token (RequestContext is DI-scoped to the call), not the root container.
    [Fact]
    public async Task Session_actor_comes_from_the_per_call_token()
    {
        await using var server = await TestServer.StartAsync("dev", "reviewer-7");
        await server.SeedAsync("STORY-001", "open", "story");

        var result = await server.CallAsync(ToolNames.ClaimNext);

        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        var stored = (await server.Services.GetRequiredService<EngineWorld>().Store.Get("STORY-001", Ct))!;
        stored.Fields[LeaseFields.ClaimedBy].ShouldBe("reviewer-7");
    }

    // Session and definition fail while composing, store options when the host starts: either way nothing is served.
    private static async Task Start(string[] args, IDictionary<string, string?>? config = null)
    {
        using var host = TestServer.Build(args, config);
        await host.StartAsync(Ct);
        await host.StopAsync(Ct);
    }
}
