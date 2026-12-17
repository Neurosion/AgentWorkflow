using System.Text.Json;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Stores.Obsidian;

// IObsidianTransport over `obsidian eval`: each call builds one fixed JS template (ObsidianScripts), runs it through an
// IObsidianRunner and maps the JSON envelope to an Outcome. Runner violations and malformed output both become Violations.
public sealed class ObsidianCli : IObsidianTransport
{
    public static readonly string BatchSizeSetting = $"{new ObsidianStoreModule().Section}:{ObsidianStoreModule.ListBatchSizeName}";

    private readonly IObsidianRunner _runner;
    private readonly int _batchSize;

    // `listBatchSize`: notes one List script reads (ObsidianStoreOptions.ListBatchSize).
    public ObsidianCli(IObsidianRunner runner, int listBatchSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(listBatchSize, 1);
        _runner = runner;
        _batchSize = listBatchSize;
    }

    public async Task<Outcome<ObsidianNote>> Read(string path, string id, CancellationToken ct)
    {
        var result = await Run(() => ObsidianScripts.Read(path, id), ct);
        if (!result.IsOk) return Outcome<ObsidianNote>.Fail(result.Violation!);
        return TryEntry(result.Value, out _, out var text, out var token)
            ? new Outcome<ObsidianNote>.Ok(new ObsidianNote(text, token))
            : BadEnvelope<ObsidianNote>("read result lacks text/token");
    }

    // One script for all ids. A script that printed nothing (ran past
    // the eval time window) is split in half and retried: reads only, so a retry is safe.
    public async Task<Outcome<IReadOnlyDictionary<string, long>>> Tokens(string folder, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var tokens = new Dictionary<string, long>(StringComparer.Ordinal);
        var failure = await ReadTokens(folder, ids, tokens, ct);
        return failure is null
            ? new Outcome<IReadOnlyDictionary<string, long>>.Ok(tokens)
            : Outcome<IReadOnlyDictionary<string, long>>.Fail(failure);
    }

    private async Task<Violation?> ReadTokens(string folder, IReadOnlyList<string> ids, Dictionary<string, long> into, CancellationToken ct)
    {
        if (ids.Count == 0) return null;
        var result = await Run(() => ObsidianScripts.Tokens(folder, ids), ct);
        if (!result.IsOk)
        {
            if (ids.Count == 1 || result.Violation!.Code is not "obsidian-no-output") return result.Violation;
            // A CLI that prints nothing for one id (the GUI binary, a misconfigured command) gains nothing from splitting: probe one id first.
            var probe = await ReadTokens(folder, ids.Take(1).ToList(), into, ct);
            if (probe is not null) return probe;
            var rest = ids.Skip(1).ToList();
            var half = rest.Count / 2;
            return await ReadTokens(folder, rest.Take(half).ToList(), into, ct) ?? await ReadTokens(folder, rest.Skip(half).ToList(), into, ct);
        }
        if (result.Value.ValueKind != JsonValueKind.Object) return BadEnvelope<bool>("tokens result is not an object").Violation;
        foreach (var entry in result.Value.EnumerateObject())
        {
            if (!entry.Value.TryGetInt64(out var token)) return BadEnvelope<bool>($"token of '{entry.Name}' is not an integer").Violation;
            into[entry.Name] = token;
        }
        return null;
    }

    // Pages through the folder, one script per batch, until a page comes back short. Any failed page fails the whole listing.
    // A filter pages over the notes it keeps, so a filter matching under a batch costs one script.
    public async Task<Outcome<IReadOnlyList<ObsidianNoteEntry>>> List(string folder, ObsidianListFilter? filter, CancellationToken ct)
    {
        var entries = new List<ObsidianNoteEntry>();
        string? after = null;
        do
        {
            var cursor = after;
            var result = await Run(() => ObsidianScripts.Find(folder, cursor, _batchSize, filter), ct);
            if (!result.IsOk) return Outcome<IReadOnlyList<ObsidianNoteEntry>>.Fail(Explained(result.Violation!));
            var page = result.Value;
            if (page.ValueKind != JsonValueKind.Object || !page.TryGetProperty("notes", out var notes) || notes.ValueKind != JsonValueKind.Array
                || !page.TryGetProperty("next", out var next) || next.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                return BadEnvelope<IReadOnlyList<ObsidianNoteEntry>>("list page lacks notes/next");
            foreach (var entry in notes.EnumerateArray())
                if (TryEntry(entry, out var id, out var text, out var token)) entries.Add(new ObsidianNoteEntry(id, text, token));
            after = next.GetString();
            if (after is not null && cursor is not null && string.CompareOrdinal(after, cursor) <= 0)
                return BadEnvelope<IReadOnlyList<ObsidianNoteEntry>>("list cursor did not advance");
        }
        while (after is not null);
        return new Outcome<IReadOnlyList<ObsidianNoteEntry>>.Ok(entries);
    }

    // Blank output on a listing page is the app's eval time window closing on a batch too large to read in time.
    private Violation Explained(Violation v) => v.Code == "obsidian-no-output"
        ? new Violation(v.Code, $"obsidian eval printed nothing for a listing batch of up to {_batchSize} notes; an eval that runs too long returns no output. Lower {BatchSizeSetting}.", v.Target)
        : v;

    public async Task<Outcome<long>> Create(string folder, string path, string id, string text, CancellationToken ct) =>
        WithLong(await Run(() => ObsidianScripts.Create(folder, path, id, text), ct), "token");

    public async Task<Outcome<long>> Write(string path, string id, long expectedToken, string text, CancellationToken ct) =>
        WithLong(await Run(() => ObsidianScripts.Write(path, id, expectedToken, text), ct), "token");

    public async Task<Outcome<bool>> Delete(string path, string id, long expectedToken, CancellationToken ct)
    {
        var result = await Run(() => ObsidianScripts.Delete(path, id, expectedToken), ct);
        return result.IsOk ? new Outcome<bool>.Ok(true) : Outcome<bool>.Fail(result.Violation!);
    }

    public async Task<Outcome<long>> Bump(string path, long floor, CancellationToken ct) =>
        WithLong(await Run(() => ObsidianScripts.Bump(path, floor), ct), "n");

    public async Task<Outcome<bool>> Unbump(string path, long number, CancellationToken ct)
    {
        var result = await Run(() => ObsidianScripts.Unbump(path, number), ct);
        return result.IsOk ? new Outcome<bool>.Ok(result.Value.ValueKind == JsonValueKind.True) : Outcome<bool>.Fail(result.Violation!);
    }

    public async Task<Outcome<long>> Acquire(string key, string owner, long nowMs, long ttlMs, CancellationToken ct) =>
        WithLong(await Run(() => ObsidianScripts.Acquire(key, owner, nowMs, ttlMs), ct), "until");

    public async Task<Outcome<bool>> Release(string key, string owner, long untilMs, CancellationToken ct)
    {
        var result = await Run(() => ObsidianScripts.Release(key, owner, untilMs), ct);
        return result.IsOk ? new Outcome<bool>.Ok(result.Value.ValueKind == JsonValueKind.True) : Outcome<bool>.Fail(result.Violation!);
    }

    private static bool TryEntry(JsonElement e, out string id, out string text, out long token)
    {
        id = "";
        text = "";
        token = 0;
        if (e.ValueKind != JsonValueKind.Object) return false;
        if (e.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String) id = i.GetString()!;
        if (!e.TryGetProperty("text", out var t) || t.ValueKind != JsonValueKind.String) return false;
        if (!e.TryGetProperty("token", out var k) || !k.TryGetInt64(out token)) return false;
        text = t.GetString()!;
        return true;
    }

    // Builds and runs one script; maps the envelope to an Outcome.
    private async Task<Outcome<JsonElement>> Run(Func<string> script, CancellationToken ct)
    {
        string code;
        try
        {
            code = script();
        }
        catch (ArgumentException e)
        {
            return Outcome<JsonElement>.Fail("invalid-value", e.Message);
        }
        var output = await _runner.Eval(code, ct);
        return output.IsOk ? ParseEnvelope(output.Value!) : Outcome<JsonElement>.Fail(output.Violation!);
    }

    internal static Outcome<JsonElement> ParseEnvelope(string output)
    {
        try
        {
            using var doc = JsonDocument.Parse(output);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return BadEnvelope<JsonElement>("not an object");
            if (root.TryGetProperty("err", out var err) && err.ValueKind == JsonValueKind.String)
            {
                var msg = root.TryGetProperty("msg", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : "";
                return Outcome<JsonElement>.Fail(err.GetString()!, msg);
            }
            return root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True && root.TryGetProperty("v", out var v)
                ? new Outcome<JsonElement>.Ok(v.Clone())
                : BadEnvelope<JsonElement>("neither ok nor err");
        }
        catch (JsonException e)
        {
            return BadEnvelope<JsonElement>(e.Message);
        }
    }

    // The integer property `name` of an ok envelope value; a missing or non-integer property is a bad envelope.
    private static Outcome<long> WithLong(Outcome<JsonElement> result, string name)
    {
        if (!result.IsOk) return Outcome<long>.Fail(result.Violation!);
        return result.Value.ValueKind == JsonValueKind.Object && result.Value.TryGetProperty(name, out var p) && p.TryGetInt64(out var n)
            ? new Outcome<long>.Ok(n)
            : BadEnvelope<long>($"missing integer '{name}'");
    }

    private static Outcome<T> BadEnvelope<T>(string why) =>
        Outcome<T>.Fail("obsidian-bad-envelope", $"Script output is not a valid envelope: {why}");
}
