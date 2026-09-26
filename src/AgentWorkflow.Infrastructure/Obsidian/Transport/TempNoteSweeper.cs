using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

// Temp notes orphaned by a crash between POST and MOVE. Singleton: the schedule is per process.
public sealed class TempNoteSweeper(IOptionsMonitor<ObsidianOptions> options, TimeProvider time)
{
    private const long NeverSwept = long.MinValue;
    private long _lastSweepTicks = NeverSwept;

    // Claimed before listing so concurrent callers skip rather than sweep twice; a failed sweep waits for the next interval.
    public async Task SweepIfDueAsync(ITempNoteStore store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        var current = options.CurrentValue;
        var now = time.GetUtcNow();
        var last = Interlocked.Read(ref _lastSweepTicks);
        if (last != NeverSwept && now.UtcTicks - last < current.TempSweepInterval.Ticks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastSweepTicks, now.UtcTicks, last) != last)
        {
            return;
        }

        foreach (var entry in await store.ListTempNotesAsync(ct))
        {
            if (TempNoteName.TryParse(entry) is { } name && now - name.CreatedAt > current.TempNoteMaxAge)
            {
                await store.DeleteTempNoteAsync(name, ct);
            }
        }
    }
}
