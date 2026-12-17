using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;

namespace AgentWorkflow.Application.Tools.Reporting;

[ToolSet(ToolProfile.Operator)]
// Recovery of plans a crash left open. Operator profile only: adopt and discard rewrite items across owners and stages, so no claim role holds them.
public sealed class RecoveryTools(IPlanRecoveryFlow recovery)
{
    [Tool(Name = ToolNames.ListPendingPlans, ReadOnly = true, Idempotent = true)]
    [Description("Plans a crash left open: plan id, items it touches, items it creates, whether another process still holds its lease (live).")]
    public async Task<ToolReply> ListPendingPlansAsync(CancellationToken ct = default) =>
        ToolReply.From(await recovery.List(ct));

    [Tool(Name = ToolNames.ResumePlans, Destructive = true, Idempotent = true)]
    [Description("Finishes or rolls back every crashed plan. A live plan (lease still held) is skipped with plan-live; a crashed plan waits for its lease to expire. Returns the counts and one outcome per plan.")]
    public async Task<ToolReply> ResumePlansAsync(CancellationToken ct = default) =>
        ToolReply.Listing(await recovery.Resume(ct), "plans");

    [Tool(Name = ToolNames.ResolvePlan, Destructive = true, Idempotent = false)]
    [Description("Adopt (finish) or discard (undo) one crashed plan. unknown-plan: no such plan. plan-not-open: already resolved. plan-live: its lease is still held, try again after it expires.")]
    public async Task<ToolReply> ResolvePlanAsync(
        [Description("Plan id from list_pending_plans.")][RegularExpression("^[A-Za-z0-9._-]+$")] string planId,
        [Description("adopt finishes the plan; discard undoes it.")][AllowedValues("adopt", "discard")] string resolution,
        CancellationToken ct = default)
    {
        if (!Enum.TryParse<PlanResolution>(resolution, ignoreCase: true, out var parsed))
            return ToolReply.From(Outcome<ResumeResult>.Fail("invalid-resolution", $"resolution must be adopt or discard, got '{resolution}'."));
        return ToolReply.Listing(await recovery.Resolve(planId, parsed, ct), "plans");
    }
}
