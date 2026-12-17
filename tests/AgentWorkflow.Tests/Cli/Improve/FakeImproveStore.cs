using System.Text.RegularExpressions;
using AgentWorkflow.Cli.Improve;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Tests.Cli.Improve;

internal sealed class FakeItem(string id, string type, string state, string? parent = null)
{
    public string Id { get; } = id;

    public string Type { get; } = type;

    public string State { get; set; } = state;

    public string? Parent { get; } = parent;

    public List<string> Blocking { get; init; } = [];

    public List<string> Permitted { get; init; } = [];

    public List<HistoryRow> History { get; init; } = [];

    public Dictionary<string, string> Parts { get; init; } = [];

    public bool Unreadable { get; init; }

    // Reading a part fails as a store fault would, not as an unreadable part.
    public bool Faulty { get; init; }

    public ItemRef Ref => new(Id, Type, State, Parent);
}

// In-memory improve store. Records what was written so a test can assert the order and the absence of writes.
internal sealed class FakeImproveStore(IEnumerable<FakeItem> seed, SendBacks? sendBacks = null) : IImproveStore
{
    private readonly List<FakeItem> _items = [.. seed];
    private int _created;

    public List<string> Writes { get; } = [];

    public List<string> QueriedTypes { get; } = [];

    public List<TimeWindow> HistoryWindows { get; } = [];

    public List<TimeWindow> SendBackWindows { get; } = [];

    public List<(string Parent, string Trigger, NewItem Entry)> Filed { get; } = [];

    public List<string> ChildrenProperties { get; } = [];

    public List<(string Id, string Trigger)> Fired { get; } = [];

    // Violations to answer the next FileAsync calls with, one per call, before it succeeds.
    public Queue<Violation> FileFailures { get; } = new();

    public int FileAttempts { get; private set; }

    // Ids whose resolve fails once with a store fault, as when a run is cut off part way through resolving the evidence.
    public HashSet<string> FireFailures { get; } = [];

    public Task<Outcome<IReadOnlyList<ItemRef>>> QueryAsync(ItemQuery query, CancellationToken ct)
    {
        QueriedTypes.Add(query.Type);
        var found = _items
            .Where(i => i.Type == query.Type)
            .Where(i => query.State is null || i.State == query.State)
            .Where(i => query.Parent is null || i.Parent == query.Parent)
            .Where(i => query.PartMatch is not { } m || Regex.IsMatch(i.Parts.GetValueOrDefault(m.Part) ?? "", m.Pattern))
            .Select(i => i.Ref)
            .ToList();
        return Task.FromResult(Outcome.Ok<IReadOnlyList<ItemRef>>(found));
    }

    public Task<Outcome<ItemInfo>> GetAsync(string id, CancellationToken ct) =>
        Task.FromResult(Find(id) is { } i
            ? Outcome.Ok(new ItemInfo(i.Id, i.Type, i.State, i.Parent, i.Blocking, i.Permitted))
            : Outcome.Fail<ItemInfo>(NotFound(id)));

    public Task<Outcome<IReadOnlyList<HistoryRow>>> HistoryAsync(string id, TimeWindow window, CancellationToken ct)
    {
        HistoryWindows.Add(window);
        return Task.FromResult(Find(id) is { } i
            ? Outcome.Ok<IReadOnlyList<HistoryRow>>(i.History)
            : Outcome.Fail<IReadOnlyList<HistoryRow>>(NotFound(id)));
    }

    public Task<Outcome<SendBacks>> SendBacksAsync(TimeWindow window, string type, IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        SendBackWindows.Add(window);
        return Task.FromResult(Outcome.Ok(sendBacks ?? new SendBacks(new Dictionary<string, int>())));
    }

    public Task<Outcome<string>> PartAsync(string id, string part, CancellationToken ct) =>
        Task.FromResult(Find(id) switch
        {
            null => Outcome.Fail<string>(NotFound(id)),
            { Faulty: true } => Outcome.Fail<string>(new Violation(ViolationCode.StoreUnavailable, $"store down reading {id}", id)),
            { Unreadable: true } => Outcome.Fail<string>(new Violation(StoreCodes.PartUnreadable, $"cannot read {id}", id)),
            var i => Outcome.Ok(i.Parts.GetValueOrDefault(part) ?? ""),
        });

    public Task<Outcome<IReadOnlyList<string>>> FileAsync(string parent, string trigger, string childrenProperty, NewItem entry, CancellationToken ct)
    {
        FileAttempts++;
        if (FileFailures.TryDequeue(out var failure)) return Task.FromResult(Outcome.Fail<IReadOnlyList<string>>(failure));
        Writes.Add($"file:{parent}");
        Filed.Add((parent, trigger, entry));
        ChildrenProperties.Add(childrenProperty);
        var id = $"NEW-{++_created}";
        _items.Add(new FakeItem(id, entry.Type, "backlog", parent) { Parts = new Dictionary<string, string>(entry.Parts) });
        return Task.FromResult(Outcome.Ok<IReadOnlyList<string>>([id]));
    }

    public Task<Outcome<string>> FireAsync(string id, string trigger, CancellationToken ct)
    {
        if (FireFailures.Remove(id)) return Task.FromResult(Outcome.Fail<string>(new Violation(ViolationCode.StoreUnavailable, "store went away", id)));
        Writes.Add($"fire:{id}");
        Fired.Add((id, trigger));
        var item = Find(id);
        if (item is null) return Task.FromResult(Outcome.Fail<string>(NotFound(id)));
        item.State = "resolved";
        return Task.FromResult(Outcome.Ok(item.State));
    }

    private FakeItem? Find(string id) => _items.FirstOrDefault(i => i.Id == id);

    private static Violation NotFound(string id) => new(ViolationCode.NotFound, $"unknown item {id}", id);
}

internal static class ImproveFixtures
{
    public const string Signature = "a|b|c";

    public static readonly DateTimeOffset Now = new(2026, 1, 10, 0, 0, 0, TimeSpan.Zero);

    public static ImproveOptions Options(int flagsPerSignature = 2, int recurrence = 2) => new()
    {
        Role = "improver",
        Actor = "improve-1",
        Detect = new DetectOptions { Types = ["task"], EscalationStates = ["blocked"], SkipReconcileCodes = ["skip-me"], WindowDays = 7 },
        Intake = new IntakeOptions
        {
            FlagType = "flag",
            FlagOpenState = "open",
            SignaturePart = "signature",
            ResolveTrigger = "resolve",
            Anchor = new AnchorOptions { Item = "ANCHOR", Trigger = "file-improvement", ChildrenProperty = "items" },
            ImprovementType = "improvement",
            BaselineMetric = "flag-recurrence",
            AbsorbStates = ["backlog"],
            Parts = new IntakePartOptions { Title = "title", Baseline = "baseline", Evidence = "evidence" },
            TitlePrefix = "Improve: ",
        },
        Verify = new VerifyOptions
        {
            AppliedState = "applied",
            Window = new WindowOptions { Days = 7, CompletedItems = 2 },
            CompletedTypes = ["story"],
            CompletedStates = ["done"],
        },
        Thresholds = new ThresholdOptions { SendBacksPerItem = 1, StateEntriesPerItem = 1, EscalationsPerItem = 1, FlagsPerSignature = flagsPerSignature, Recurrence = recurrence },
    };

    public static FakeItem Anchor(params string[] permitted) => new("ANCHOR", "story", "in-progress") { Permitted = [.. permitted] };

    public static FakeItem Flag(string id, string signature, params string[] permitted) =>
        new(id, "flag", "open") { Parts = new Dictionary<string, string> { ["signature"] = signature }, Permitted = [.. permitted] };

    public static HistoryRow Row(string to, string at, string from = "x") => new(from, to, "r", "a", DateTimeOffset.Parse(at, null, System.Globalization.DateTimeStyles.AssumeUniversal));
}
