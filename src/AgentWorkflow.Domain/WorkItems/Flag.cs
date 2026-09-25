using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.WorkItems;

public sealed record Flag(int Number, string Status, RoleName RaisedBy, string Category, string Summary, TaskId? Task = null)
{
    public const string Open = "open";

    public int Number { get; init => field = Positive(value); } = Positive(Number);

    public string Status { get; init => field = Require.NonBlank(value, nameof(Status)); } = Require.NonBlank(Status, nameof(Status));

    public string Category { get; init => field = Require.NonBlank(value, nameof(Category)); } = Require.NonBlank(Category, nameof(Category));

    public string Summary { get; init => field = Require.NonBlank(value, nameof(Summary)); } = Require.NonBlank(Summary, nameof(Summary));

    public string Id => $"F-{Number}";

    private static int Positive(int number) =>
        number > 0 ? number : throw new ArgumentOutOfRangeException(nameof(Number), number, "Flag numbers start at 1.");
}
