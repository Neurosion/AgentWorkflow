using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Primitives;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Application.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentWorkflow.Composition;

// The one path a tool call takes, for every interface: identity, role gate, item scope, argument check, tool, call log.
// The MCP server and the aw verbs both end here, so a call gets the same answer and the same refusals from either.
internal sealed partial class ToolCalls(
    ToolCatalog catalog,
    IIdentitySource identity,
    RequestContextHolder holder,
    IServiceProvider services,
    ILoggerFactory loggers,
    TelemetryHost host)
{
    public const string InvalidToken = "invalid-token";

    private static readonly string[] ItemKeys = ["id", "item", "itemId", "item_id"];
    private const string TriggerKey = "trigger";

    // A name outside the catalog is refused by the caller's own protocol (MCP: unknown tool); here it fails the role gate like any tool the role may not call.
    public async Task<ToolReply> InvokeAsync(string tool, IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        try
        {
            // Registered inside the containment below: a bad-token throw becomes the same refusal whatever the interface.
            var refusal = TokenRefusal.Of(() =>
            {
                holder.Value = identity.Resolve(TokenOf(arguments));
                return null;
            });
            if (refusal is not null)
            {
                return ToolReply.Error([new Violation(InvalidToken, refusal, ToolArguments.TokenKey)]);
            }

            // The live call span and context every step inside carries; null while nothing listens.
            using var traced = CallTelemetry.BeginCall(tool, host.Name, holder.Value?.WorkflowId, holder.Value?.Role, ItemOf(arguments), TriggerOf(arguments));
            // One store memo per call: its reads list the store at most once (RequestMemo).
            using var memo = RequestMemo.Begin();
            var started = Stopwatch.GetTimestamp();
            var reply = await GatedAsync(tool, arguments, ct);
            await RecordAsync(tool, arguments, reply, Stopwatch.GetElapsedTime(started), ct);
            return reply;
        }
        catch (JsonException)
        {
            return ToolReply.Error([new Violation(ViolationCode.Rejected, "An argument could not be parsed.", null)]);
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            LogToolFailed(loggers.CreateLogger<ToolCalls>(), e, tool);
            return ToolReply.Internal(e, TokenOf(arguments));
        }
    }

    private async Task<ToolReply> GatedAsync(string tool, IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken ct)
    {
        var access = ToolAccess.Check(services.GetRequiredService<EngineAccess>(), catalog.Names, services.GetRequiredService<IActorContext>().Actor.Role.Value, tool);
        if (access is not null)
        {
            return ToolReply.Error([access]);
        }

        if (ItemScope.Refusal(holder.Value?.Item, tool, arguments) is { } outOfScope)
        {
            return ToolReply.Error([outOfScope]);
        }

        var definition = catalog.Find(tool)!;
        if (ToolArguments.Check(definition.Listed(identity.DeclaresToken), arguments) is { } invalid)
        {
            return ToolReply.Error([invalid]);
        }

        var bound = arguments.Where(a => a.Key != ToolArguments.TokenKey).ToDictionary(a => a.Key, a => (object?)a.Value);
        var result = await definition.Function.InvokeAsync(new AIFunctionArguments(bound) { Services = services }, ct);
        return result as ToolReply ?? throw new InvalidOperationException($"Tool '{tool}' did not return a ToolReply.");
    }

    private async Task RecordAsync(string tool, IReadOnlyDictionary<string, JsonElement> arguments, ToolReply reply, TimeSpan elapsed, CancellationToken ct)
    {
        try
        {
            var actor = services.GetRequiredService<IActorContext>().Actor;
            var item = ItemOf(arguments) ?? (reply.IsError ? null : ItemOfReply(reply.Text));
            var (type, state) = await TagsOfAsync(item, actor, ct);
            services.GetRequiredService<ICallLog>().Record(new CallRecord(
                DateTimeOffset.UtcNow,
                tool,
                holder.Value?.WorkflowId ?? "",
                actor.Role.Value,
                actor.Id.Value,
                item,
                reply.IsError,
                (long)elapsed.TotalMilliseconds,
                arguments.Sum(a => Encoding.UTF8.GetByteCount(a.Key) + Encoding.UTF8.GetByteCount(a.Value.GetRawText())),
                Encoding.UTF8.GetByteCount(reply.Text),
                0,
                arguments.ContainsKey(ToolArguments.TokenKey) && !identity.DeclaresToken,
                reply.ViolationCodes(),
                type,
                state,
                host.Name,
                null,
                reply.Rules(),
                reply.Targets()));
        }
        catch (InvalidOperationException)
        {
            // No identity for this call: nothing to attribute.
        }
    }

    // The item's type and state as the store holds them after the call. One extra read, made only while a telemetry listener is
    // attached; a failed read leaves the tags empty rather than failing the call.
    private async Task<(string Type, string State)> TagsOfAsync(string? item, Actor actor, CancellationToken ct)
    {
        if (item is null || !CoreTelemetry.Enabled)
        {
            return ("", "");
        }

        try
        {
            var read = await services.GetRequiredService<EngineWorld>().Service.GetItem(item, actor.Role.Value, actor.Id.Value, ct);
            return read.IsOk
                ? (read.Value!.Item.Fields.GetValueOrDefault(HierarchyFields.Type) as string ?? "", read.Value.Item.State)
                : ("", "");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return ("", "");
        }
    }

    // A call that names no item (claim_next) names it in its answer.
    private static string? ItemOfReply(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                ? ItemKeys.Select(k => doc.RootElement.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null).FirstOrDefault(v => v is not null)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TokenOf(IReadOnlyDictionary<string, JsonElement> arguments) =>
        arguments.TryGetValue(ToolArguments.TokenKey, out var token) && token.ValueKind == JsonValueKind.String ? token.GetString() : null;

    private static string? TriggerOf(IReadOnlyDictionary<string, JsonElement> arguments) =>
        arguments.TryGetValue(TriggerKey, out var trigger) && trigger.ValueKind == JsonValueKind.String ? trigger.GetString() : null;

    private static string? ItemOf(IReadOnlyDictionary<string, JsonElement> arguments)
    {
        foreach (var key in ItemKeys)
        {
            if (arguments.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String)
            {
                return v.GetString();
            }
        }

        return null;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Tool '{Tool}' failed.")]
    private static partial void LogToolFailed(ILogger logger, Exception exception, string? tool);
}
