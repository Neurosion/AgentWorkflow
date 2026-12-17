using System.Security.Cryptography;
using AgentWorkflow.Application.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using AgentWorkflow.Composition;

namespace AgentWorkflow.Cli.Hosting;

// Token signing (TokenOptions, JWT) stays behind this composition-root boundary; Cli/MintTokenCommand
// only ever sees an IHost and calls Mint, keeping Cli/ free of host construction details
// (see tests/AgentWorkflow.Tests/Architecture/CompositionRootTests.cs).
public static class MintTokenHost
{
    // Deliberately not AddAgentWorkflowServer: minting a token needs only the signing key, not a valid
    // workflow registry, Obsidian settings, etc. --workflow/--role/--actor read straight off IConfiguration.
    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = HostBuilders.Create(args);
        builder.Logging.ClearProviders();
        DefaultPrivateKey(builder);
        builder.Services.AddTokenMinting(builder.Configuration.GetSection(WorkflowComposition.SessionSection));
        AddPassphrase(builder.Services, builder.Configuration);
        builder.Services.AddSingleton<ITokenMinter>(sp => EncryptedMinter(
            sp.GetRequiredService<IOptions<TokenOptions>>(), sp.GetRequiredService<IPassphraseSource>(), sp.GetRequiredService<TimeProvider>()));
        HostBuilders.NamePublicKeySource(builder.Services, builder.Configuration);
        return builder;
    }

    // Explicit --private-key, then a configured Session:PrivateKeyPath, then the key setup generated (see SigningKeys).
    // PostConfigure: runs once all configuration sources are in.
    private static void DefaultPrivateKey(HostApplicationBuilder builder)
    {
        var config = builder.Configuration;
        builder.Services.PostConfigure<TokenOptions>(o =>
        {
            if (config["private-key"] is { Length: > 0 } given)
            {
                o.PrivateKeyPath = given;
            }
            else if (string.IsNullOrWhiteSpace(o.PrivateKeyPath) && config["workflow"] is { Length: > 0 } workflowId)
            {
                o.PrivateKeyPath = SigningKeys.DefaultPrivateKeyPath(o.PublicKeyPath, config["keys-dir"] ?? SigningKeys.DefaultKeysDir, workflowId);
            }
        });
    }

    // The passphrase source the settings choose: the console prompt, or (opted in) an environment variable or file. Registered last-wins so a
    // host can replace it. The unattended-source warning goes to stderr, the server's log channel.
    public static void AddPassphrase(IServiceCollection services, IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);
        services.AddSingleton(_ => config.GetSection(PassphraseSection).Get<PassphraseOptions>() ?? new PassphraseOptions());
        services.AddSingleton<IPassphraseSource>(sp =>
        {
            var chosen = PassphraseSources.From(sp.GetRequiredService<PassphraseOptions>(), new ConsolePassphrase(), line => Console.Error.WriteLine($"WARNING: {line}"), WorkflowComposition.SessionSection);
            return chosen.IsOk ? chosen.Value! : throw new InvalidOperationException(chosen.Violation!.Message);
        });
    }

    public const string PassphraseSection = WorkflowComposition.SessionSection + ":Passphrase";

    public const string PassphrasePrompt = "Signing key passphrase: ";

    // Opens the encrypted private key with the passphrase when the minter is first used, so a command that never signs never prompts.
    public static ITokenMinter EncryptedMinter(IOptions<TokenOptions> options, IPassphraseSource passphrase, TimeProvider time) =>
        new LazyMinter(() =>
        {
            var key = EcdsaKeys.PrivateEncrypted(options, new Prompting(passphrase));
            if (!key.IsOk) throw new InvalidOperationException(key.Violation!.Message);
            // Options validation cannot open an encrypted key, so the pairing is checked here, with the key open.
            if (!string.IsNullOrWhiteSpace(options.Value.PublicKeyPath))
            {
                using var publicKey = (ECDsa)((ECDsaSecurityKey)EcdsaKeys.Public(options)).ECDsa;
                var mine = key.Value!.ExportParameters(false).Q;
                var theirs = publicKey.ExportParameters(false).Q;
                if (!mine.X!.AsSpan().SequenceEqual(theirs.X) || !mine.Y!.AsSpan().SequenceEqual(theirs.Y))
                    throw new InvalidOperationException($"{EcdsaKeys.PrivateSetting} '{options.Value.PrivateKeyPath}' is not the pair of {EcdsaKeys.PublicSetting} '{options.Value.PublicKeyPath}'.");
            }

            return new SignedTokenMinter(new SigningCredentials(new ECDsaSecurityKey(key.Value!), SecurityAlgorithms.EcdsaSha256), options, time);
        });

    private sealed class Prompting(IPassphraseSource inner) : IPassphraseSource
    {
        public AgentWorkflow.Core.Contracts.Outcome<char[]> Read(string prompt) => inner.Read(PassphrasePrompt);
    }

    private sealed class LazyMinter(Func<ITokenMinter> create) : ITokenMinter
    {
        // PublicationOnly: a wrong passphrase or a failed read is not cached, so the next call asks again instead of failing until the host restarts.
        private readonly Lazy<ITokenMinter> _minter = new(create, LazyThreadSafetyMode.PublicationOnly);

        public string Mint(TokenClaims claims) => _minter.Value.Mint(claims);
    }

    public static string Mint(IHost host, string workflowId, string? role, string? actor, string? item = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.Services.GetRequiredService<ITokenMinter>().Mint(new TokenClaims(workflowId, role, actor, item));
    }
}
