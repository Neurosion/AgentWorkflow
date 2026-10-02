using AgentWorkflow.Application.Worktrees;
using AgentWorkflow.Infrastructure.Worktrees;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Mcp.Composition;

internal sealed class WorktreeOptions
{
    public string RepoRoot { get; set; } = "";

    public string BranchPattern { get; set; } = "task/{id}";

    public string PathPattern { get; set; } = "agents/worktrees/{id}";
}

internal static class WorktreeComposition
{
    public const string Section = "Worktree";

    public static IServiceCollection AddWorktrees(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<WorktreeOptions>().Bind(config.GetSection(Section))
            .Validate(o => o.BranchPattern.Contains(WorktreeLayout.IdToken, StringComparison.Ordinal)
                && o.PathPattern.Contains(WorktreeLayout.IdToken, StringComparison.Ordinal), $"{Section} patterns must contain {WorktreeLayout.IdToken}.");
        services.AddSingleton<IWorktreeGateway, GitWorktreeGateway>();

        // A server with no Worktree:RepoRoot still starts; open_worktree then fails and {worktree} has no value.
        services.AddScoped(sp =>
        {
            var o = sp.GetRequiredService<IOptions<WorktreeOptions>>().Value;
            return new WorktreeLayout(o.RepoRoot, o.BranchPattern, o.PathPattern);
        });
        services.AddScoped<OpenWorktree>();
        return services;
    }
}
