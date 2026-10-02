using AgentWorkflow.Application.Commands;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Commands;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkflow.Mcp.Composition;

public static class CommandComposition
{
    public const string PathKey = "Commands:Path";

    // The catalog is the allowlist: without Commands:Path no workflow may run a command. An invalid file stops
    // startup, so a broken allowlist is never half-applied.
    public static IServiceCollection AddCommands(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(Catalog(config[PathKey], Path.IsPathRooted(config["Worktree:RepoRoot"] ?? "")));
        services.AddSingleton<ICommandRunner, ProcessCommandRunner>();
        services.AddScoped<TransitionCommands>();
        return services;
    }

    public static ICommandCatalog Catalog(string? path, bool hasRepo = false)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return YamlCommandCatalog.Empty;
        }

        return YamlCommandCatalog.Load(path, CommandHost.Process(hasRepo)) switch
        {
            Outcome<YamlCommandCatalog>.Ok ok => ok.Value,
            Outcome<YamlCommandCatalog>.Failed failed => throw new InvalidOperationException(
                $"Invalid command catalog '{path}':{Environment.NewLine}{string.Join(Environment.NewLine, failed.Violations.Select(v => v.Message))}"),
            _ => throw new InvalidOperationException("Unreachable."),
        };
    }
}
