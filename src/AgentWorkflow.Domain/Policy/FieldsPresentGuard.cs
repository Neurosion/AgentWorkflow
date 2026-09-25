using System.Text.Json;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Policy;

// Checks stage output fields; DoR/DoD are configured combinations of this and sections-present.
public sealed class FieldsPresentGuard(IReadOnlyList<string> fields) : IGuard
{
    public const string GuardName = "fields-present";

    public string Name => GuardName;

    public IReadOnlyList<Violation> Check(GuardContext context) =>
        fields
            .Where(f => !context.Output.TryGet(f, out var value) || IsEmpty(value))
            .Select(f => new Violation(ViolationCode.GuardFailed, $"Output field '{f}' is missing or empty.", f))
            .ToList();

    private static bool IsEmpty(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()),
        JsonValueKind.Array => value.GetArrayLength() == 0,
        JsonValueKind.Object => !value.EnumerateObject().Any(),
        _ => false,
    };
}
