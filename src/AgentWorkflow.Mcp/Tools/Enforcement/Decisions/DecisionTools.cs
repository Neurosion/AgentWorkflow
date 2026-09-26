using System.ComponentModel;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Enforcement.Decisions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentWorkflow.Mcp.Tools.Enforcement.Decisions;

[McpServerToolType]
public sealed class DecisionTools(AskDecision askDecision, AnswerDecision answerDecision)
{
    [McpServerTool(Name = ToolNames.AskDecision, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Park the item you hold the lease on in its type's park state with a question for a human. Your lease is kept.")]
    public async Task<CallToolResult> AskDecisionAsync(
        [Description("Work item id.")] string item,
        [Description("The question.")] string question,
        [Description("Options to choose from, if any.")] string[]? options = null,
        CancellationToken ct = default) =>
        ToolResults.From(await askDecision.RunAsync(item, question, options, ct));

    [McpServerTool(Name = ToolNames.AnswerDecision, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Answer a parked item's pending decision; the item returns to the state it was asked from.")]
    public async Task<CallToolResult> AnswerDecisionAsync(
        [Description("Work item id.")] string item,
        [Description("The answer.")] string answer,
        CancellationToken ct) =>
        ToolResults.From(await answerDecision.RunAsync(item, answer, ct));
}
