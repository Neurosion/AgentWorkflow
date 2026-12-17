using System.Text;
using System.Text.Json;
using AgentWorkflow.Application.Files;

namespace AgentWorkflow.Application.Telemetry;

// One file per UTC day, one JSON line per applied transition. Appends use the same SharedAppend discipline as JsonlCallLog.
public sealed class JsonlTransitionLog : ITransitionLog
{
    private static readonly TimeSpan LockWait = TimeSpan.FromMilliseconds(250);

    private readonly string _folder;

    public JsonlTransitionLog(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        _folder = Path.GetFullPath(folder);
    }

    public void Record(TransitionEvent transition)
    {
        ArgumentNullException.ThrowIfNull(transition);
        try
        {
            Directory.CreateDirectory(_folder);
            var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(transition, JsonlCallLog.Json) + "\n");
            // False (lock wait exceeded) drops the event, like a failed write.
            _ = SharedAppend.TryAppend(Path.Combine(_folder, $"{transition.At.UtcDateTime:yyyy-MM-dd}.jsonl"), line, LockWait);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Telemetry is optional; the transition is already written.
        }
    }
}
