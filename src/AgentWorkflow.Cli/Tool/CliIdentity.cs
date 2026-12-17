using AgentWorkflow.Application.Security;
using AgentWorkflow.Composition;
using Microsoft.Extensions.Configuration;

namespace AgentWorkflow.Cli.Tool;

// The CLI's identity inputs. The Identity settings (command line, env vars, --env-file) are IdentityOptions; the host merges them with
// the credential's claims once, or signs them into a credential when there is none (see IdentityOptionsAdopter).
public static class CliIdentity
{
    // The settings the way a host reads them: env vars, then the --env-file layers, then the command line. For `mint`, which starts no host.
    public static IdentityOptions Settings(IReadOnlyList<string> serverArgs)
    {
        var configuration = new ConfigurationManager();
        configuration.AddEnvironmentVariables();
        configuration.AddCommandLine([.. serverArgs]);
        HostBuilders.AddEnvFile(configuration);
        return configuration.GetSection(IdentityOptions.Section).Get<IdentityOptions>() ?? new IdentityOptions();
    }

    // The claims to sign: workflow defaults to "default", actor to the user name plus the role.
    public static TokenClaims ClaimsOf(IdentityOptions settings) =>
        new(
            string.IsNullOrWhiteSpace(settings.Workflow) ? "default" : settings.Workflow,
            Blank(settings.Role),
            Blank(settings.Actor) ?? (Blank(settings.Role) is { } role ? $"{UserName}-{role}" : UserName),
            Blank(settings.Item));

    public static string UserName => Environment.UserName.ToLowerInvariant();

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
