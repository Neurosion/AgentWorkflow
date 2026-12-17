using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentWorkflow.Application.Files;

namespace AgentWorkflow.Application.Telemetry;

// One file per UTC day, one JSON line per call. Several server processes append to the same file through SharedAppend:
// Windows appends atomically through the OS; elsewhere a per-file, same-user, machine-wide lock serialises writers.
// A record that cannot take the lock within LockWait is dropped so the call is not delayed. Readers must skip lines
// they cannot parse.
public sealed class JsonlCallLog : ICallLog, ICallLogReader
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static readonly TimeSpan LockWait = TimeSpan.FromMilliseconds(250);

    private readonly string _folder;

    public JsonlCallLog(string folder, int retentionDays, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        _folder = Path.GetFullPath(folder);
        Prune(retentionDays, (clock ?? TimeProvider.System).GetUtcNow());
    }

    public static string FileFor(string folder, DateTimeOffset at) => Path.Combine(folder, $"{at.UtcDateTime:yyyy-MM-dd}.jsonl");

    public void Record(CallRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        try
        {
            Directory.CreateDirectory(_folder);
            var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record, Json) + "\n");
            // False (lock wait exceeded) drops the record, like a failed write.
            _ = SharedAppend.TryAppend(FileFor(_folder, record.At), line, LockWait);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Telemetry is optional; the call has already succeeded or failed on its own terms.
        }
    }

    public IReadOnlyList<CallRecord> Read(DateTimeOffset since)
    {
        var records = new List<CallRecord>();
        if (!Directory.Exists(_folder))
        {
            return records;
        }

        // Day files are named by UTC date, so older files can be skipped by name.
        foreach (var file in Directory.EnumerateFiles(_folder, "*.jsonl").Order(StringComparer.Ordinal)
                     .Where(f => string.CompareOrdinal(Path.GetFileName(f), $"{since.UtcDateTime:yyyy-MM-dd}.jsonl") >= 0))
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    if (Parse(line) is { } record && record.At >= since)
                    {
                        records.Add(record);
                    }
                }
            }
            catch (IOException)
            {
                // Pruned or locked mid-read: show what was read.
            }
        }

        return records;
    }

    private static CallRecord? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<CallRecord>(line, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Retention by whole days: delete files older than the window. Zero or less keeps everything.
    private void Prune(int retentionDays, DateTimeOffset now)
    {
        if (retentionDays <= 0 || !Directory.Exists(_folder))
        {
            return;
        }

        var oldest = now.UtcDateTime.Date.AddDays(-retentionDays);
        foreach (var file in Directory.EnumerateFiles(_folder, "*.jsonl"))
        {
            var named = DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var day);
            if (!named || day >= oldest)
            {
                continue;
            }

            try
            {
                File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Another process holds it; the next start retries.
            }
        }
    }
}
