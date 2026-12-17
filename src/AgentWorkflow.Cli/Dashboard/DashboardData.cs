using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Cli.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkflow.Cli.Dashboard;

public sealed record ProjectView(string Workflow, HumanInboxView? Inbox, WorkflowFlowView? Flow, string? Error);

// Read-only: one entry per configured workflow, each failure shown beside the others rather than failing the page.
public static class DashboardData
{
    public static async Task<IReadOnlyList<ProjectView>> GatherAsync(IServiceProvider services, string role, string actor, CancellationToken ct)
    {
        var views = new List<ProjectView>();
        foreach (var id in DashboardHost.WorkflowIds(services))
        {
            views.Add(await ProjectAsync(services, id, role, actor, ct));
        }

        return views;
    }

    private static async Task<ProjectView> ProjectAsync(IServiceProvider services, string id, string role, string actor, CancellationToken ct)
    {
        try
        {
            await using var scope = DashboardHost.ScopeFor(services, id, role, actor);
            var sp = scope.ServiceProvider;
            var inbox = await sp.GetRequiredService<IHumanInboxFlow>().RunAsync(ct);
            var flow = await sp.GetRequiredService<IWorkflowFlowView>().RunAsync(CallsFor(services, id), ct);
            return (inbox, flow) is (Outcome<HumanInboxView>.Ok i, Outcome<WorkflowFlowView>.Ok f)
                ? new(id, i.Value, f.Value, null)
                : new(id, null, null, WithHint(string.Join(" ", Violations(inbox).Concat(Violations(flow)).Select(v => v.Message).Distinct())));
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or HttpRequestException)
        {
            return new(id, null, null, e.Message);
        }
    }
    // A week of this workflow's calls feeds the per-item error and token figures.
    private static IReadOnlyList<CallRecord> CallsFor(IServiceProvider services, string workflow) =>
        services.GetService<ICallLogReader>()?.Read(DateTimeOffset.UtcNow.AddDays(CallWindowDays)).Where(c => c.Workflow == workflow).ToList() ?? [];

    private const int CallWindowDays = -7;

    // The dashboard loads the workflow with the same rules as the server, so its env file needs the same command catalog.
    private static string WithHint(string message) =>
        message.Contains("is not configured on this server", StringComparison.Ordinal) || message.Contains("is unavailable on this server", StringComparison.Ordinal)
            ? $"{message} Set the same Commands__Path (and Worktree__RepoRoot) in the dashboard's env file as the MCP server uses."
            : message;

    private static IEnumerable<Violation> Violations<T>(Outcome<T> outcome) => outcome is Outcome<T>.Failed f ? f.Violations : [];

}
