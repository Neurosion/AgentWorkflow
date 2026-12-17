using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Application.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AgentWorkflow.Composition;

namespace AgentWorkflow.Cli.Hosting;

public static class ToolHost
{
    // The shared wiring only: tool verbs print the reply on stdout and any failure on stderr, so no logs.
    // Plus the signer that turns Identity settings into a credential when none is given; the key is read only then.
    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = HostBuilders.Create(args);
        builder.Logging.ClearProviders();
        builder.AddAgentWorkflowServices(TelemetryNames.Hosts.Cli);
        MintTokenHost.AddPassphrase(builder.Services, builder.Configuration);
        builder.Services.AddSingleton<IIdentitySigner, KeySigner>();
        return builder;
    }

    // Workflow "default" and actor <user>-<role> unless set; the private key is Session:PrivateKeyPath, else the one beside the recorded public key.
    private sealed class KeySigner(IOptions<TokenOptions> session, TimeProvider time, IPassphraseSource passphrase) : IIdentitySigner
    {
        public string Sign(IdentityOptions options)
        {
            var claims = Tool.CliIdentity.ClaimsOf(options);
            var configured = session.Value;
            var privateKey = string.IsNullOrWhiteSpace(configured.PrivateKeyPath)
                ? SigningKeys.DefaultPrivateKeyPath(configured.PublicKeyPath, SigningKeys.DefaultKeysDir, claims.WorkflowId)
                : configured.PrivateKeyPath;
            // One minter per key: opening an encrypted key costs a slow key derivation, which in-process hosts must not repeat per call.
            var minter = _minters.GetOrAdd(privateKey, path => MintTokenHost.EncryptedMinter(
                Options.Create(new TokenOptions { PublicKeyPath = configured.PublicKeyPath, PrivateKeyPath = path, Lifetime = configured.Lifetime }),
                passphrase, time));
            return minter.Mint(claims);
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ITokenMinter> _minters = new();
    }
}
