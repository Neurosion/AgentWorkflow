using System.Text.Json;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Application.Flows;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkflow.Cli.Dashboard;

public sealed record ActRequest(string Workflow, string Item, string Trigger, JsonElement Output);

// State is the item's state after the move; Violations is every reason a refused move was refused.
public sealed record ActResult(bool Ok, string? State, IReadOnlyList<ViolationView> Violations);

// The dashboard's only write path: the same Submit the MCP tool runs, as the dashboard's human identity, so every rule still applies.
public static class DashboardActions
{
    public static async Task<ActResult> ActAsync(IServiceProvider services, string role, string actor, ActRequest request, CancellationToken ct)
    {
        if (!DashboardHost.WorkflowIds(services).Contains(request.Workflow, StringComparer.Ordinal))
        {
            return new(false, null, [new("rejected", $"Unknown workflow '{request.Workflow}'.", "workflow")]);
        }

        await using var scope = DashboardHost.ScopeFor(services, request.Workflow, role, actor);
        var outcome = await scope.ServiceProvider.GetRequiredService<ISubmitFlow>().RunAsync(request.Item, request.Output, request.Trigger, false, ct);
        return outcome switch
        {
            Outcome<SubmitView>.Ok ok => new(true, ok.Value.State, []),
            Outcome<SubmitView>.Failed failed => new(false, null, ViolationView.Of(failed.Violations)),
            _ => throw new InvalidOperationException("Unknown outcome."),
        };
    }
}
