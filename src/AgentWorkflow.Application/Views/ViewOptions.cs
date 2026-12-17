namespace AgentWorkflow.Application.Views;

// How much of an item's text `get_item` returns. A string part longer than MaxPartChars (UTF-16 chars) is cut to that many
// characters and listed in ItemView.TruncatedParts with its full length; one at the limit is not cut.
public sealed class ViewOptions
{
    public const int DefaultMaxPartChars = 200;

    public int MaxPartChars { get; set; } = DefaultMaxPartChars;
}
