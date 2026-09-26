using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

// Temp notes orphaned by a crash between POST and MOVE. Singleton: the schedule is per process.
// Runs inside a create, so it never fails one (only caller cancellation escapes) and deletes at most TempSweepMaxDeletes.
public sealed partial class TempNoteSweeper(IOptionsMonitor<ObsidianOptions> options, TimeProvider time, ILogger<TempNoteSweeper> logger)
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

        IReadOnlyList<string> entries;
        try
        {
            entries = await store.ListTempNotesAsync(ct);
        }
        catch (Exception e) when (!IsCallerCancellation(e, ct))
        {
            LogListFailed(e);
            return;
        }

        var expired = entries
            .Select(TempNoteName.TryParse)
            .OfType<TempNoteName>()
            .Where(name => now - name.CreatedAt > current.TempNoteMaxAge)
            .Take(current.TempSweepMaxDeletes);
        foreach (var name in expired)
        {
            try
            {
                await store.DeleteTempNoteAsync(name, ct);
            }
            catch (Exception e) when (!IsCallerCancellation(e, ct))
            {
                LogDeleteFailed(e, name.Value);
            }
        }
    }

    private static bool IsCallerCancellation(Exception e, CancellationToken ct) => e is OperationCanceledException && ct.IsCancellationRequested;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Temp note sweep could not list the temp folder.")]
    private partial void LogListFailed(Exception e);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Temp note sweep could not delete {TempNote}.")]
    private partial void LogDeleteFailed(Exception e, string tempNote);
}
