using AgentWorkflow.Application.Commands;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Commands;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentWorkflow.Mcp.Composition;

public static class CommandComposition
{
    public const string PathKey = "Commands:Path";

    // The catalog is the allowlist: without Commands:Path no workflow may run a command. An invalid file stops
    // startup, so a broken allowlist is never half-applied. Later edits are picked up live; an invalid edit keeps the last good catalog.
    public static IServiceCollection AddCommands(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(sp => Catalog(
            config[PathKey],
            Path.IsPathRooted(config["Worktree:RepoRoot"] ?? ""),
            message => sp.GetService<ILoggerFactory>()?.CreateLogger("Commands").LogWarning("{Message}", message)));
        services.AddSingleton<ICommandRunner, ProcessCommandRunner>();
        services.AddScoped<TransitionCommands>();
        return services;
    }

    public static ICommandCatalog Catalog(string? path, bool hasRepo = false, Action<string>? report = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return YamlCommandCatalog.Empty;
        }

        return ReloadingCommandCatalog.Load(path, CommandHost.Process(hasRepo), report) switch
        {
            Outcome<ReloadingCommandCatalog>.Ok ok => ok.Value,
            Outcome<ReloadingCommandCatalog>.Failed failed => throw new InvalidOperationException(
                $"Invalid command catalog '{path}':{Environment.NewLine}{string.Join(Environment.NewLine, failed.Violations.Select(v => v.Message))}"),
            _ => throw new InvalidOperationException("Unreachable."),
        };
    }
}
