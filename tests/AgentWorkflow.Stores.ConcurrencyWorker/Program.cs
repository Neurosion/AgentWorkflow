using System.Globalization;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using AgentWorkflow.Stores.ConcurrencyWorker;
using AgentWorkflow.Stores.FileSystem;

// One contending process for the file store's concurrency tests. It waits for the shared start time, runs its mode against the
// store root, and reports one line per outcome on stdout: `ok <id> [detail]`, `refused <code>`, `lease <item>`, then `done`.
// Modes: update, create, claim, read, plan-crash, plan-touch, resume, pending, submit, fault.
// A mode that throws prints `error <type> <message>` and exits 1 without `done`: the tests treat any error line as a failure.
var parsed = WorkerArgs.Parse(args);
if (parsed is null)
{
    Console.Error.WriteLine("usage: <mode> --root <dir> --workflow <yaml> --start <utcTicks> --id <worker> [--count n] [--crash-after k] [--target <item>]");
    return 2;
}

return await Run(parsed);

static string[] KnownModes() => ["update", "create", "claim", "read", "plan-crash", "plan-touch", "resume", "pending", "submit", "fault"];

static async Task<int> Run(WorkerArgs a)
{
    var wait = new DateTime(a.Start, DateTimeKind.Utc) - DateTime.UtcNow;
    if (wait > TimeSpan.Zero) await Task.Delay(wait);

    var files = new FileStateStore(a.Root);
    var log = new FilePlanLog(Path.Combine(a.Root, "plans"));
    IStateStore seam = a.CrashAfter is { } k ? new CrashAfterApplies(files, k) : files;
    // Retries are off: a lost race reaches the report as the code the store gave, which is what the tests assert on.
    // This differs from the server's retry options, so results here do not measure the server's retry behaviour.
    var retry = new FireRetryOptions { RetryCount = 0 };
    var wrapped = ResilientStore.Wrap(TracedStore.Wrap(seam), retry);
    var built = EngineWorld.Build(wrapped, (IItemIndex)wrapped, log, a.Workflow, retry, planLeaseTtl: a.LeaseTtl);
    if (!built.IsOk)
    {
        Console.Error.WriteLine($"build-failed {built.Violation!.Code}: {built.Violation.Message}");
        return 3;
    }

    var world = built.Value!;
    var ct = CancellationToken.None;
    if (!KnownModes().Contains(a.Mode)) return Unknown(a.Mode);
    int code;
    try
    {
        code = a.Mode switch
        {
            "update" => await Update(wrapped, a, ct),
            "create" => await Create(wrapped, a, ct),
            "claim" => await Claim(world, a, ct),
            "read" => await Read(wrapped, a, ct),
            "plan-crash" => await AddTasks(world, a, ct),
            "plan-touch" => await Touch(world, a, ct),
            "resume" => await Resume(files, log, a, ct),
            "pending" => await Pending(files, log, a, ct),
            "submit" => await SubmitTouches(world, wrapped, a, ct),
            "fault" => throw new InvalidOperationException("injected fault"),
            _ => 2,
        };
    }
    catch (Exception ex)
    {
        Console.WriteLine(ErrorLine(ex));
        return 1;
    }

    Console.WriteLine("done");
    return code;
}

static string ErrorLine(Exception ex) => $"error {ex.GetType().Name} {ex.Message.ReplaceLineEndings(" ")}";

static int Unknown(string mode)
{
    Console.Error.WriteLine($"unknown mode '{mode}'");
    return 2;
}

// Read-modify-write on the counter item: each ok line is one increment the store accepted.
static async Task<int> Update(IStateStore store, WorkerArgs a, CancellationToken ct)
{
    const string counter = "CTR-1";
    for (var i = 0; i < a.Count; i++)
    {
        var item = await store.Get(counter, ct);
        if (item is null) { Console.WriteLine("refused unknown-item"); continue; }
        var value = item.Fields.TryGetValue("count", out var v) && v is not null ? Convert.ToInt64(v.ToString(), CultureInfo.InvariantCulture) : 0;
        var applied = await store.Apply(counter, item.Token, [new SetField("count", value + 1)], ct);
        Console.WriteLine(applied.IsOk ? $"ok {counter} {value + 1}" : $"refused {applied.Violation!.Code}");
    }
    return 0;
}

// Ids from the store's counter, then the item itself: every ok id is unique across workers.
static async Task<int> Create(IStateStore store, WorkerArgs a, CancellationToken ct)
{
    var counter = (IIdCounter)store;
    var creator = (IItemCreator)store;
    for (var i = 0; i < a.Count; i++)
    {
        var next = await counter.Next("STORY-", 0, ct);
        if (!next.IsOk) { Console.WriteLine($"refused {next.Violation!.Code}"); continue; }
        var id = $"STORY-{next.Value:000}";
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = "story", ["title"] = $"by {a.Id}" };
        var made = await creator.Create(new ItemSnapshot(id, "open", fields, 0), ct);
        Console.WriteLine(made.IsOk ? $"ok {id}" : $"refused {made.Violation!.Code}");
    }
    return 0;
}

// One round per item STORY-001..count: every worker claims the same item, so exactly one `lease` line appears per round across workers.
static async Task<int> Claim(EngineWorld world, WorkerArgs a, CancellationToken ct)
{
    for (var round = 1; round <= a.Count; round++)
    {
        var item = $"STORY-{round:000}";
        var claimed = await world.Service.ClaimNext("dev", a.Id, item, ct);
        Console.WriteLine(claimed.IsOk ? $"lease {claimed.Value!.Item.Id}" : $"refused {claimed.Violation!.Code}");
    }
    return 0;
}

// Every item read whole, repeatedly, while others write: a read that fails is a `refused read-failed <n> <id>:<code>[,<id>:<code>...]` line.
static async Task<int> Read(IStateStore store, WorkerArgs a, CancellationToken ct)
{
    var index = (IItemIndex)store;
    for (var i = 0; i < a.Count; i++)
    {
        var found = await index.Search(new ItemFilter(), ct);
        var all = found.Items;
        // Find skips a corrupt file; Search names it, so a torn or undecodable item reaches the report instead of vanishing from the listing.
        var failures = found.Unreadable.Select(u => $"{u.Target}:{u.Code}").ToList();
        foreach (var item in all)
        {
            var fetched = await store.Fetch(item.Id, ct);
            if (!fetched.IsOk) failures.Add($"{item.Id}:{fetched.Violation!.Code}");
        }
        Console.WriteLine(failures.Count == 0 ? $"ok find {all.Count}" : $"refused read-failed {failures.Count} {string.Join(',', failures)}");
    }
    return 0;
}

// Files two child tasks on the target story: a multi-step plan. With --crash-after the process dies mid-plan.
static async Task<int> AddTasks(EngineWorld world, WorkerArgs a, CancellationToken ct)
{
    var output = new Dictionary<string, object?>
    {
        ["items"] = new List<object?>
        {
            new Dictionary<string, object?> { ["type"] = "task", ["key"] = "t1", ["title"] = "first" },
            new Dictionary<string, object?> { ["type"] = "task", ["key"] = "t2", ["title"] = "second" },
        },
    };
    return Report(await world.Service.Submit(a.Target, "architect", a.Id, "add-task", output, ct));
}

static async Task<int> Touch(EngineWorld world, WorkerArgs a, CancellationToken ct) =>
    Report(await world.Service.Submit(a.Target, "dev", a.Id, "touch", null, ct));

// Every worker fires the plain `touch` action again and again on the same working items (--target is a comma list, taken in turn),
// so each submit opens and closes a plan while the other processes do the same. `ok <id> <state>` carries the state the store holds after.
static async Task<int> SubmitTouches(EngineWorld world, IStateStore store, WorkerArgs a, CancellationToken ct)
{
    var targets = a.Target.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    for (var i = 0; i < a.Count; i++)
    {
        var target = targets[i % targets.Length];
        var fired = await world.Service.Submit(target, "dev", a.Id, "touch", null, ct);
        if (!fired.IsOk) { Console.WriteLine($"refused {fired.Violation!.Code}"); continue; }
        var item = await store.Get(target, ct);
        Console.WriteLine($"ok {target} {item?.State}");
    }
    return 0;
}

static int Report(Outcome<FireResult> fired)
{
    Console.WriteLine(fired.IsOk ? $"ok {string.Join(',', fired.Value!.Applied)}" : $"refused {fired.Violation!.Code}");
    return 0;
}

// The engine a restarted host would build over the same store and log.
static PlanningEngine Engine(FileStateStore files, FilePlanLog log, WorkerArgs a)
{
    var loaded = EngineWorld.Load(a.Workflow).Value!;
    return new PlanningEngine(files, loaded.Registry, loaded.Actions, log, loaded.ToEngineOptions(), leaseTtl: a.LeaseTtl);
}

static async Task<int> Resume(FileStateStore files, FilePlanLog log, WorkerArgs a, CancellationToken ct)
{
    var resumed = await Engine(files, log, a).Resume(ct);
    Console.WriteLine(resumed.IsOk ? $"ok resumed {resumed.Value!.Completed} {resumed.Value.RolledBack} {resumed.Value.Unresolved}" : $"refused {resumed.Violation!.Code}");
    return 0;
}

static async Task<int> Pending(FileStateStore files, FilePlanLog log, WorkerArgs a, CancellationToken ct)
{
    var pending = await Engine(files, log, a).Pending(ct);
    Console.WriteLine(pending.IsOk ? $"ok pending {string.Join(',', pending.Value!.Select(p => p.PlanId))}" : $"refused {pending.Violation!.Code}");
    return 0;
}
