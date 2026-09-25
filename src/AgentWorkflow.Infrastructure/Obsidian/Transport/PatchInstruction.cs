using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

public enum PatchOperation
{
    Replace,
    Prepend,
    Append,
}

// Payload kind is fixed per target type: the plugin rejects a JSON body on a heading (400 InvalidPatchInstruction).
public sealed class PatchInstruction
{
    private readonly string _targetType;
    private readonly JsonNode _target;
    private readonly PatchOperation _operation;
    private readonly string _payloadField;
    private readonly JsonNode? _payload;
    private readonly bool _createTargetIfMissing;

    private PatchInstruction(string targetType, JsonNode target, PatchOperation operation, string payloadField, JsonNode? payload, bool createTargetIfMissing)
    {
        _targetType = targetType;
        _target = target;
        _operation = operation;
        _payloadField = payloadField;
        _payload = payload;
        _createTargetIfMissing = createTargetIfMissing;
    }

    public static PatchInstruction Heading(IReadOnlyList<string> path, PatchOperation operation, string markdown, bool createTargetIfMissing = false)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(markdown);
        return new("heading", new JsonArray([.. path.Select(p => JsonValue.Create(p))]), operation, "content", JsonValue.Create(markdown), createTargetIfMissing);
    }

    public static PatchInstruction Frontmatter(string key, PatchOperation operation, JsonNode? value, bool createTargetIfMissing = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return new("frontmatter", JsonValue.Create(key), operation, "value", value?.DeepClone(), createTargetIfMissing);
    }

    internal JsonObject ToJson(ConcurrencyToken ifMatch)
    {
        var json = new JsonObject
        {
            ["targetType"] = _targetType,
            ["target"] = _target.DeepClone(),
            ["operation"] = _operation.ToString().ToLowerInvariant(),
            [_payloadField] = _payload?.DeepClone(),
            ["ifMatch"] = ifMatch.Value,
        };
        if (_createTargetIfMissing)
        {
            json["createTargetIfMissing"] = true;
        }

        return json;
    }
}
