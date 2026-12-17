using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;

namespace AgentWorkflow.Stores.FileSystem;

// One JSON file per plan id, written temp+rename. Serialized in-process by a semaphore.
// Open (and Unresolved) logs live at <dir>/<planId>.json. Close(Committed|RolledBack) writes the log to <dir>/<planId>.closed.json
// (plan ids hold no '.', so the names never collide), deletes the open copy, then sweeps. The closed copy is the marker that protects
// a crash or failed delete between those steps: it wins on Read and hides the open copy from OpenPlanIds, so a closed plan never reads
// as open. A sweep (at most once per interval) deletes only markers older than SweepAge (open copy first, then the marker): a fresh marker may still be read or
// replaced by another process, and on Windows a file whose delete is pending denies every open and rename with
// UnauthorizedAccessException until the last handle closes. A swept plan reads as unknown (Read returns null, Applied/Close fail
// unknown-plan). A copy that stays denied past the retry window surfaces as plan-contended, a lost race the caller may fire again; Close reports plan-log-busy instead, because its steps are already applied.
public sealed class FilePlanLog : IPlanLog
{
    private const string ClosedSuffix = ".closed.json";

    private readonly string _dir;
    private static readonly TimeSpan DefaultSweepAge = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RetryCap = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxSweepInterval = TimeSpan.FromSeconds(5);
    private const int LoadAttempts = 40;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeSpan _sweepAge;
    private readonly TimeSpan _sweepInterval;
    private readonly TimeProvider _clock;
    private DateTimeOffset _nextSweep;

    public FilePlanLog(string directory, TimeSpan? sweepAge = null, TimeProvider? clock = null)
    {
        _sweepAge = sweepAge ?? DefaultSweepAge;
        _sweepInterval = _sweepAge < MaxSweepInterval ? _sweepAge : MaxSweepInterval;
        _clock = clock ?? TimeProvider.System;
        _dir = Path.GetFullPath(directory);
        Directory.CreateDirectory(_dir);
        Sweep();
    }

    public Task<Outcome<PlanLogRecord?>> Read(string planId, CancellationToken ct = default) =>
        Locked(() => Load(planId, ct), ct);

    // A corrupt log file fails the whole listing: resume must not silently skip a plan it cannot read.
    public Task<Outcome<IReadOnlyList<string>>> OpenPlanIds(CancellationToken ct = default) =>
        Locked(async () =>
        {
            var open = new List<string>();
            foreach (var file in Directory.EnumerateFiles(_dir, "*.json").Order(StringComparer.Ordinal))
            {
                var id = Path.GetFileNameWithoutExtension(file);
                if (id.Contains('.') || File.Exists(ClosedPathOf(id))) continue; // a closed log (or the leftover open copy of one) is never open
                var loaded = await Load(id, ct);
                if (!loaded.IsOk) return Outcome<IReadOnlyList<string>>.Fail(loaded.Violation!);
                if (loaded.Value is { Status: LogStatus.Open } record) open.Add(record.PlanId);
            }
            return new Outcome<IReadOnlyList<string>>.Ok(open);
        }, ct);

    // Idempotent: an existing log is kept, so a resumed run does not lose its applied list.
    public Task<Outcome<bool>> Begin(string planId, IPlanSteps steps, IUndoable undo, IHasEffects effects, CancellationToken ct = default) =>
        Locked(async () =>
        {
            if (!IsSafeId(planId)) return BadId(planId);
            if (File.Exists(PathOf(planId)) || File.Exists(ClosedPathOf(planId))) return new Outcome<bool>.Ok(true);
            return await Save(new PlanLogRecord(planId, LogStatus.Open, steps.Steps, undo.PreImages, [], effects.Effects), ct);
        }, ct);

    public Task<Outcome<bool>> Applied(string planId, LogApplied entry, CancellationToken ct = default) =>
        Update(planId, r => r with { Applied = [.. r.Applied, entry] }, ct);

    public async Task<Outcome<IReadOnlyList<LogApplied>>> AppliedSoFar(string planId, CancellationToken ct = default)
    {
        var loaded = await Locked(() => Load(planId, ct), ct);
        if (!loaded.IsOk) return Outcome<IReadOnlyList<LogApplied>>.Fail(loaded.Violation!);
        return new Outcome<IReadOnlyList<LogApplied>>.Ok(loaded.Value?.Applied ?? []);
    }

    public async Task<Outcome<bool>> Close(string planId, LogStatus status, CancellationToken ct = default)
    {
        var result = await Update(planId, r => r with { Status = status }, ct);
        // Close runs after the steps are applied, so a log that stays contended must not read as a lost race (the caller would fire the written change again).
        if (!result.IsOk && result.Violation!.Code == PlanCodes.PlanContended)
            return Outcome<bool>.Fail(PlanCodes.LogBusy, $"Plan '{planId}' is applied but its log could not be closed: {result.Violation.Message}");
        if (result.IsOk) await Locked(() => { Sweep(); return Task.FromResult(true); }, ct);
        return result;
    }

    private Task<Outcome<bool>> Update(string planId, Func<PlanLogRecord, PlanLogRecord> change, CancellationToken ct) =>
        Locked(async () =>
        {
            var loaded = await Load(planId, ct);
            if (!loaded.IsOk) return Outcome<bool>.Fail(loaded.Violation!);
            if (loaded.Value is null) return Outcome<bool>.Fail("unknown-plan", $"No log for plan '{planId}'.");
            return await Save(change(loaded.Value), ct);
        }, ct);

    private async Task<T> Locked<T>(Func<Task<T>> body, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await body(); }
        finally { _gate.Release(); }
    }

    private async Task<Outcome<PlanLogRecord?>> Load(string planId, CancellationToken ct)
    {
        if (!IsSafeId(planId)) return Outcome<PlanLogRecord?>.Fail("bad-plan-id", $"Unsafe plan id '{planId}'.");
        // The closed copy wins: between writing it and deleting the open copy both exist.
        foreach (var path in new[] { ClosedPathOf(planId), PathOf(planId) })
        {
            for (var attempt = 0; ; attempt++)
            {
                if (!File.Exists(path)) break;
                try
                {
                    // Delete sharing: another engine's temp+rename over this file must not fail on our read handle (Windows).
                    await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
                    using var buffer = new MemoryStream();
                    await stream.CopyToAsync(buffer, ct);
                    return new Outcome<PlanLogRecord?>.Ok(JsonSerializer.Deserialize<PlanLogRecord>(buffer.ToArray(), PlanLogJson.Options));
                }
                catch (JsonException e)
                {
                    return Outcome<PlanLogRecord?>.Fail("corrupt-log", $"Log for plan '{planId}' is corrupt: {e.Message}");
                }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                {
                    break; // moved or swept by another engine after the Exists check; try the next copy
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Delete-pending or briefly locked by another process. A copy that is gone on the next look was swept.
                    if (attempt >= LoadAttempts) return Outcome<PlanLogRecord?>.Fail(PlanCodes.PlanContended, $"Log for plan '{planId}' stayed unreadable: {e.Message}");
                    await Task.Delay(Math.Min(5 * (attempt + 1), 100), ct);
                }
            }
        }
        return new Outcome<PlanLogRecord?>.Ok(null);
    }

    private static bool IsClosing(LogStatus status) => status is LogStatus.Committed or LogStatus.RolledBack;

    // Best effort and never throws: a file held by a reader, or one that vanishes, is skipped and met again next sweep.
    // The open copy goes before its marker, so a failed delete never leaves a plan that looks open.
    private void Sweep()
    {
        var now = _clock.GetUtcNow();
        if (now < _nextSweep) return; // a sweep lists every marker; once per interval keeps a close O(1) under load
        _nextSweep = now + _sweepInterval;
        try
        {
            var cutoff = now.UtcDateTime - _sweepAge;
            foreach (var marker in Directory.EnumerateFiles(_dir, "*" + ClosedSuffix))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(marker) > cutoff) continue;
                    var id = Path.GetFileName(marker)[..^ClosedSuffix.Length];
                    File.Delete(PathOf(id));
                    File.Delete(marker);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // held by a concurrent reader or already gone
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // directory vanished or unreadable; the next sweep tries again
        }
    }

    private async Task<Outcome<bool>> Save(PlanLogRecord record, CancellationToken ct)
    {
        byte[] bytes;
        try { bytes = JsonSerializer.SerializeToUtf8Bytes(record, PlanLogJson.Options); }
        catch (NotSupportedException e) { return Outcome<bool>.Fail("invalid-value", e.Message); }

        var closing = IsClosing(record.Status);
        var target = closing ? ClosedPathOf(record.PlanId) : PathOf(record.PlanId);
        var temp = PathOf(record.PlanId) + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllBytesAsync(temp, bytes, ct);
        // Another process reading or deleting the target makes Windows deny the replace. Retry to a time cap, then give the race back.
        var started = _clock.GetTimestamp();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, target, overwrite: true);
                break;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (_clock.GetElapsedTime(started) > RetryCap || ct.IsCancellationRequested)
                {
                    DeleteQuietly(temp);
                    return Outcome<bool>.Fail(PlanCodes.PlanContended, $"Log for plan '{record.PlanId}' stayed locked: {e.Message}");
                }
                try { await Task.Delay(Math.Min(5 * (attempt + 1), 100), ct); }
                catch (OperationCanceledException) { DeleteQuietly(temp); throw; }
            }
        }
        // The closed copy now supersedes the open one; if the delete fails the sweep removes the leftover.
        if (closing)
        {
            try { File.Delete(PathOf(record.PlanId)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return new Outcome<bool>.Ok(true);
    }

    private static void DeleteQuietly(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private string PathOf(string planId) => Path.Combine(_dir, planId + ".json");

    private string ClosedPathOf(string planId) => Path.Combine(_dir, planId + ClosedSuffix);

    private static bool IsSafeId(string id) =>
        id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static Outcome<bool> BadId(string id) => Outcome<bool>.Fail("bad-plan-id", $"Unsafe plan id '{id}'.");
}

// Explicit JSON shape: WriteOp carries a "type" discriminator; object? values map to long/double/string/bool/List/Dictionary.
internal static class PlanLogJson
{
    public static readonly JsonSerializerOptions Options = Build();

    private static JsonSerializerOptions Build()
    {
        var o = new JsonSerializerOptions { WriteIndented = true };
        o.Converters.Add(new JsonStringEnumConverter());
        o.Converters.Add(new WriteOpConverter());
        o.Converters.Add(new ValueConverter());
        return o;
    }

    public static object? Map(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => Map(p.Value), StringComparer.Ordinal),
        JsonValueKind.Array => e.EnumerateArray().Select(Map).ToList(),
        JsonValueKind.Number => e.TryGetInt64(out var l) ? (object)l : e.GetDouble(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    public static void WriteValue(Utf8JsonWriter w, object? v)
    {
        switch (v)
        {
            case null: w.WriteNullValue(); break;
            case string s: w.WriteStringValue(s); break;
            case bool b: w.WriteBooleanValue(b); break;
            case long or int or short or sbyte or byte or ushort or uint:
                w.WriteNumberValue(Convert.ToInt64(v, CultureInfo.InvariantCulture)); break;
            case double or float or decimal:
                WriteDouble(w, Convert.ToDouble(v, CultureInfo.InvariantCulture)); break;
            case IEnumerable<KeyValuePair<string, object?>> obj:
                w.WriteStartObject();
                foreach (var (k, x) in obj)
                {
                    w.WritePropertyName(k);
                    WriteValue(w, x);
                }
                w.WriteEndObject();
                break;
            case IEnumerable list:
                w.WriteStartArray();
                foreach (var x in list) WriteValue(w, x);
                w.WriteEndArray();
                break;
            default: throw new NotSupportedException($"Unsupported value type {v.GetType().Name}.");
        }
    }

    // A double stays a double on read-back: keep a fraction marker so 1.0 does not become long 1.
    private static void WriteDouble(Utf8JsonWriter w, double d)
    {
        if (!double.IsFinite(d)) throw new NotSupportedException("Non-finite double is not representable in JSON.");
        var text = d.ToString("R", CultureInfo.InvariantCulture);
        w.WriteRawValue(text.AsSpan().IndexOfAny('.', 'E', 'e') >= 0 ? text : text + ".0");
    }

    private sealed class ValueConverter : JsonConverter<object>
    {
        public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            Map(JsonDocument.ParseValue(ref reader).RootElement);

        public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options) => WriteValue(writer, value);
    }

    private sealed class WriteOpConverter : JsonConverter<WriteOp>
    {
        public override WriteOp Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var e = JsonDocument.ParseValue(ref reader).RootElement;
            return Str(e, "type") switch
            {
                "set-state" => new SetState(Str(e, "state")),
                "set-field" => new SetField(Str(e, "name"), Val(e, "value")),
                "emit-event" => new EmitEvent(Str(e, "name"), Obj(e, "data")),
                "emit-to" => new EmitTo(Str(e, "itemId"), Str(e, "name"), Obj(e, "data")),
                "create-item" => new CreateItem(Str(e, "id"), Str(e, "state"), Obj(e, "fields")),
                var t => throw new JsonException($"Unknown write op type '{t}'."),
            };
        }

        public override void Write(Utf8JsonWriter w, WriteOp op, JsonSerializerOptions options)
        {
            w.WriteStartObject();
            switch (op)
            {
                case SetState s:
                    w.WriteString("type", "set-state");
                    w.WriteString("state", s.State);
                    break;
                case SetField f:
                    w.WriteString("type", "set-field");
                    w.WriteString("name", f.Name);
                    Prop(w, "value", f.Value);
                    break;
                case EmitEvent ev:
                    w.WriteString("type", "emit-event");
                    w.WriteString("name", ev.Name);
                    Prop(w, "data", ev.Data);
                    break;
                case EmitTo et:
                    w.WriteString("type", "emit-to");
                    w.WriteString("itemId", et.ItemId);
                    w.WriteString("name", et.Name);
                    Prop(w, "data", et.Data);
                    break;
                case CreateItem c:
                    w.WriteString("type", "create-item");
                    w.WriteString("id", c.Id);
                    w.WriteString("state", c.State);
                    Prop(w, "fields", c.Fields);
                    break;
                default: throw new NotSupportedException($"Unsupported write op {op.GetType().Name}.");
            }
            w.WriteEndObject();
        }

        private static void Prop(Utf8JsonWriter w, string name, object? v)
        {
            w.WritePropertyName(name);
            WriteValue(w, v);
        }

        private static string Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()! : throw new JsonException($"Missing '{name}'.");

        private static object? Val(JsonElement e, string name) => e.TryGetProperty(name, out var p) ? Map(p) : null;

        private static Dictionary<string, object?> Obj(JsonElement e, string name) =>
            Val(e, name) as Dictionary<string, object?> ?? throw new JsonException($"Missing object '{name}'.");
    }
}
