using AgentWorkflow.Core.Contracts;
using System.Text.Json;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Cli.Agents.Sessions;
using AgentWorkflow.Tests.Cli.Agents.Sessions;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Tests.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;
using AgentWorkflow.Composition;

namespace AgentWorkflow.Tests.Mcp.Composition;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RunTrustAnchorCollection
{
    public const string Name = "run-trust-anchor";
}

// A run's server trusts the root public key (from its settings or the --env-file the run forwards) and accepts only tokens chained to it.
// The factory's real session is launched exactly as an agent client would: mcp.json env as process env, mcp.json args as the command line.
[Collection(RunTrustAnchorCollection.Name)]
public sealed class RunTrustAnchorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("aw-trust").FullName;
    private readonly Dictionary<string, string?> _restore = [];
    private readonly DelegatedRunCredentials _credentials = new(RunGrants.Root(DateTimeOffset.UtcNow), TimeProvider.System);
    private readonly List<IDisposable> _live = [];

    public void Dispose()
    {
        _credentials.Dispose();
        foreach (var live in _live)
        {
            live.Dispose();
        }

        foreach (var (name, previous) in _restore)
        {
            Environment.SetEnvironmentVariable(name, previous);
        }

        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task A_delegated_token_chained_to_the_root_key_validates()
    {
        var (credential, server) = await LaunchAsync();

        server.Services.GetRequiredService<ITokenValidator>().Validate(credential).Role.ShouldBe("dev");
    }

    [Fact]
    public async Task A_token_chained_to_another_root_key_is_rejected()
    {
        var (_, server) = await LaunchAsync();
        using var other = System.Security.Cryptography.ECDsa.Create();
        other.ImportFromPem(File.ReadAllText(TestKeys.Other.PrivateKeyPath));
        var scope = new TokenScope("default", new HashSet<string> { "dev" }, null, DateTimeOffset.UtcNow.AddHours(1));
        using var grant = ((Outcome<RunGrant>.Ok)TokenAttenuation.MintRoot(other, scope, TimeProvider.System)).Value;
        var foreign = ((Outcome<string>.Ok)TokenAttenuation.Narrow(grant, new TokenClaims("default", "dev", "dev-1", "ITEM-1", DateTimeOffset.UtcNow.AddMinutes(30)), TimeProvider.System)).Value;

        Should.Throw<InvalidTokenException>(() => server.Services.GetRequiredService<ITokenValidator>().Validate(foreign));
    }

    private async Task<(string Credential, IHost Server)> LaunchAsync()
    {
        var envFile = Path.Combine(_root, "local.env");
        File.WriteAllText(envFile, $"Session__PublicKeyPath={TestKeys.Primary.PublicKeyPath}\n");
        var options = new AgentSessionOptions(
            "aw", ["--env-file", envFile], new Dictionary<string, string> { ["Session__PublicKeyPath"] = TestKeys.Primary.PublicKeyPath }, [], [], _root);
        var factory = new AgentSessionFactory(options, _ => null);
        var issued = await _credentials.IssueAsync("dev", "dev-1", "ITEM-1", TimeSpan.FromMinutes(31), CancellationToken.None);
        var credential = ((Outcome<string>.Ok)issued).Value;
        var launch = new AgentLaunch("ITEM-1", "dev", "dev-1", credential, "do the work", new AgentLimits(null, null, null), _root);
        var session = ((Outcome<AgentSession>.Ok)factory.Create(launch)).Value;
        _live.Add(session);

        var entry = JsonDocument.Parse(File.ReadAllText(session.McpConfigPath)).RootElement.GetProperty("mcpServers").GetProperty("agentworkflow");
        foreach (var variable in entry.GetProperty("env").EnumerateObject())
        {
            _restore.TryAdd(variable.Name, Environment.GetEnvironmentVariable(variable.Name));
            Environment.SetEnvironmentVariable(variable.Name, variable.Value.GetString());
        }

        var args = entry.GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToArray();
        var builder = HostBuilders.Create(args);
        builder.Services.AddTokenValidation(builder.Configuration.GetSection(WorkflowComposition.SessionSection));
        var server = builder.Build();
        _live.Add(server);
        return (credential, server);
    }
}
