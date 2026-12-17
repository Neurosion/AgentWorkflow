namespace AgentWorkflow.Cli.Improve;

// What improve needs of an item. A projection: the store behind the port owns the real shape.
public sealed record ItemRef(string Id, string Type, string State, string? Parent);

// BlockingCodes: codes of the blocking reconcile findings. PermittedTriggers: the moves the improve identity may fire now.
public sealed record ItemInfo(string Id, string Type, string State, string? Parent, IReadOnlyList<string> BlockingCodes, IReadOnlyList<string> PermittedTriggers);

public sealed record HistoryRow(string From, string To, string Role, string Actor, DateTimeOffset At);

// Open on either side.
public sealed record TimeWindow(DateTimeOffset? From = null, DateTimeOffset? To = null);

// A scan the reporting cap cut short fails instead of returning a short list, so ByItem is complete.
public sealed record SendBacks(IReadOnlyDictionary<string, int> ByItem);

// Type and State narrow the scan; PartMatch is a part name and a regex over that part's text.
public sealed record ItemQuery(string Type, string? State = null, string? Parent = null, (string Part, string Pattern)? PartMatch = null);

// Parts includes the title part: its name is a setting, not something the port knows.
public sealed record NewItem(string Type, IReadOnlyDictionary<string, string> Parts);

public static class StoreCodes
{
    // The item was read but a part holds something other than text.
    public const string PartUnreadable = "part-unreadable";
}

// Exit codes the command returns. Findings: thresholds crossed, a regression, or unreadable evidence. NotReady: the verify window is still open. Interrupted: cancelled by the operator.
public enum ImproveExit
{
    Ok = 0,
    Findings = 1,
    Usage = 2,
    StoreFailure = 3,
    NotReady = 4,
    Interrupted = 130,
}

public interface IImproveClock
{
    DateTimeOffset Now { get; }
}
