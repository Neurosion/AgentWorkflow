using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

internal static class Invalid
{
    public static IEnumerable<Violation> If(bool violated, Func<Violation> violation) => violated ? [violation()] : [];

    public static Violation Rejected(string message, string? target) => new(ViolationCode.Rejected, message, target);

    public static Violation State(ItemTypeDefinition type, StateName state, string what) =>
        new(ViolationCode.UndeclaredState, $"{what} '{state}' is not a state of type '{type.Name}'.", state.Value);

    public static Violation Type(ItemTypeName type, string what) =>
        new(ViolationCode.UndeclaredType, $"{what} '{type}' is not a declared type.", type.Value);

    public static Violation Child(ItemTypeName parent, ItemTypeName child, string what) =>
        new(ViolationCode.IllegalChild, $"{what}: '{child}' is not an allowed child of '{parent}'.", child.Value);
}
